# release-local.ps1 — ローカル署名付き Velopack リリース
#
# SimplySign (Certum クラウド署名) は Desktop 接続 + スマホトークンが必要で
# GitHub Actions からは署名できないため、リリースは本スクリプトでローカル実行する。
#
# 前提:
#   - SimplySign Desktop が接続済み (証明書が CurrentUser\My に見えていること)
#   - Directory.Build.props の <Version> がリリースしたいバージョンになっていること (/vava 済み)
#   - D:\Dev\Secret\secrets.json に cloudflare.api_token があること
#
# 使い方:
#   pwsh scripts/release-local.ps1                # フルリリース (build + sign + upload + cleanup)
#   pwsh scripts/release-local.ps1 -SkipUpload    # ビルド + 署名のみ (アップロードしない動作確認用)
#   pwsh scripts/release-local.ps1 -PreflightOnly # 外部ツール・認証・R2 の事前確認のみ
#   pwsh scripts/release-local.ps1 -Runtimes win-x64   # 対象 RID を絞る (テスト用)
#   ./scripts/release-local.ps1 -UploadOnly -UploadFiles @('Kiriha-win-Setup.exe') # 配信先を照合済みの未完了分だけ再送

[CmdletBinding()]
param(
    [switch]$SkipUpload,
    [switch]$PreflightOnly,
    [switch]$UploadOnly,
    [AllowEmptyCollection()][string[]]$UploadFiles,
    [string[]]$Runtimes = @('win-x64', 'win-arm64'),
    [string]$VerificationRoot
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$ReleaseStopwatch = [System.Diagnostics.Stopwatch]::StartNew()
$selectiveUpload = $PSBoundParameters.ContainsKey('UploadFiles')
if ($selectiveUpload -and -not $UploadOnly) { throw 'UploadFiles は UploadOnly と組み合わせて指定してください' }

$Bucket = 'kiriha-updates'
$BaseUrl = 'https://kiriha.kagayoi.com'
$ZoneName = 'kagayoi.com'
$AccountId = '10901bfadbf1005164774a7350082985'
$SecretsPath = 'D:\Dev\Secret\secrets.json'
$CertSubjectName = 'Open Source Developer Yuichiro Shinozaki'
$SignParams = "/n `"$CertSubjectName`" /fd SHA256 /td SHA256 /tr http://time.certum.pl"
$WranglerVersion = '4.152.0'
$RuntimeMatrix = @{
    'win-x64'   = @{ PlatformTarget = 'x64';   Channel = 'win' }
    'win-arm64' = @{ PlatformTarget = 'ARM64'; Channel = 'win-arm64' }
}

$RepoRoot = Split-Path -Parent $PSScriptRoot
Set-Location $RepoRoot

function Invoke-Native {
    param([string]$Description, [scriptblock]$Block)
    $timer = [System.Diagnostics.Stopwatch]::StartNew()
    & $Block
    $exitCode = $LASTEXITCODE
    $timer.Stop()
    Write-Host ("  ⏱️  {0}: {1:N1} 秒" -f $Description, $timer.Elapsed.TotalSeconds)
    if ($exitCode -ne 0) {
        throw "$Description が失敗しました (exit $exitCode)"
    }
}

function Initialize-NativeCompiler {
    param([string]$Runtime)
    $vsPath = & (Join-Path $vsInstallerDir 'vswhere.exe') -latest -prerelease -products '*' -property installationPath
    if (-not $vsPath) { throw 'Visual Studio のインストール先が見つかりません' }
    Import-Module (Join-Path $vsPath 'Common7\Tools\Microsoft.VisualStudio.DevShell.dll')
    $targetArch = if ($Runtime -eq 'win-arm64') { 'arm64' } else { 'amd64' }
    # 繰り返し初期化するとPATHが伸び、VsDevCmdの上限で切替に失敗する。呼出前のPATHへ戻す。
    $env:PATH = $NativeCompilerBasePath
    Enter-VsDevShell -VsInstallPath $vsPath -SkipAutomaticLocation -Arch $targetArch -HostArch amd64
    $expectedArch = if ($Runtime -eq 'win-arm64') { 'arm64' } else { 'x64' }
    if ($env:VSCMD_ARG_TGT_ARCH -ne $expectedArch) {
        throw "ネイティブコンパイラーの対象CPUを切り替えられませんでした: $Runtime"
    }
}

function Protect-SetupUserData {
    param($Plan)
    $installer = Join-Path $ArtifactsDir "Kiriha-$($Plan.Channel)-Setup.exe"
    $innerSignature = Get-AuthenticodeSignature -LiteralPath $installer
    if ($innerSignature.Status -ne 'Valid' -or $innerSignature.SignerCertificate.Subject -notlike "CN=$CertSubjectName*") {
        throw "埋め込む Setup の署名が不正です: $installer"
    }
    Initialize-NativeCompiler $Plan.Runtime
    $setupPublish = Join-Path $VerificationRoot "setup-$($Plan.Runtime)"
    $setupBuild = Join-Path $VerificationRoot "setup-build-$($Plan.Runtime)"
    Invoke-Native "設定保全 Setup の publish ($($Plan.Runtime))" {
        dotnet publish src/Kiriha.Setup/Kiriha.Setup.csproj -c Release -r $Plan.Runtime `
            -p:PlatformTarget=$($Plan.PlatformTarget) -p:IlcUseEnvironmentalTools=true `
            -p:SetupPayloadPath=$installer -o $setupPublish --artifacts-path $setupBuild
    }
    $protectedSetup = Join-Path $setupPublish 'Kiriha.Setup.exe'
    $signTool = (Get-Command signtool.exe -ErrorAction Stop).Source
    Invoke-Native "設定保全 Setup の署名 ($($Plan.Runtime))" {
        & $signTool sign /n $CertSubjectName /fd SHA256 /td SHA256 /tr http://time.certum.pl $protectedSetup
    }
    $signature = Get-AuthenticodeSignature -LiteralPath $protectedSetup
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notlike "CN=$CertSubjectName*") {
        throw "設定保全 Setup の署名検証に失敗しました: $protectedSetup"
    }
    # vpk の assets manifest は名前・種別だけを持つ。最終ハッシュはこの置換後に確定する。
    Copy-Item -LiteralPath $protectedSetup -Destination $installer -Force
}

function Assert-PackagePayload {
    param([string]$ArchivePath, [string]$Runtime, [string]$PayloadPrefix)
    $expectedMachine = if ($Runtime -eq 'win-arm64') { 0xAA64 } else { 0x8664 }
    $inspection = Join-Path $VerificationRoot ("payload-" + [IO.Path]::GetFileName($ArchivePath))
    New-Item -ItemType Directory -Path $inspection -Force | Out-Null
    $archive = [IO.Compression.ZipFile]::OpenRead($ArchivePath)
    try {
        # AOT本体に加え、ML推論に必須のネイティブDLLが実際の配布物へ入っていることを確認する。
        foreach ($name in @('Kiriha.exe', 'DirectML.dll', 'onnxruntime.dll', 'onnxruntime_providers_shared.dll')) {
            $entry = $archive.GetEntry($PayloadPrefix + $name)
            if (-not $entry -or $entry.Length -eq 0) { throw "配布物に必須ファイルがありません: $ArchivePath / $name" }
            $extracted = Join-Path $inspection $name
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $extracted, $true)
            $reader = [IO.BinaryReader]::new([IO.File]::OpenRead($extracted))
            try {
                if ($reader.ReadUInt16() -ne 0x5A4D) { throw "PE形式ではありません: $name" }
                $reader.BaseStream.Position = 0x3C
                $reader.BaseStream.Position = $reader.ReadInt32()
                if ($reader.ReadUInt32() -ne 0x4550 -or $reader.ReadUInt16() -ne $expectedMachine) {
                    throw "配布物の対象CPUが一致しません: $ArchivePath / $name / $Runtime"
                }
            } finally { $reader.Dispose() }
            if ($name -eq 'Kiriha.exe') {
                $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($extracted)
                if ("$($info.FileMajorPart).$($info.FileMinorPart).$($info.FileBuildPart)" -ne $version) {
                    throw "配布物内のアプリの版が一致しません: $ArchivePath"
                }
                $signature = Get-AuthenticodeSignature -LiteralPath $extracted
                if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notlike "CN=$CertSubjectName*") {
                    throw "配布物内のアプリの署名が不正です: $ArchivePath"
                }
            }
        }
    } finally { $archive.Dispose() }
    Write-Host "  ✅ 配布物の本体・MLランタイム・CPU・版・署名: $([IO.Path]::GetFileName($ArchivePath))"
}

function Initialize-Wrangler {
    New-Item -ItemType Directory -Path $WranglerToolDir -Force | Out-Null
    Invoke-Native 'Wrangler の準備' {
        pnpm --dir $WranglerToolDir add --ignore-workspace --save-exact `
            --allow-build=esbuild --allow-build=sharp --allow-build=workerd `
            "wrangler@$WranglerVersion"
    }
    if (-not (Test-Path $WranglerCommand)) {
        throw "Wrangler の実行ファイルが見つかりません: $WranglerCommand"
    }

    $versionOutput = @(& $WranglerCommand --version 2>&1)
    $exitCode = $LASTEXITCODE
    if ($exitCode -ne 0 -or $versionOutput -notcontains $WranglerVersion) {
        throw "Wrangler $WranglerVersion の起動確認に失敗しました: $($versionOutput -join ' ')"
    }
    Write-Host "Wrangler: $WranglerVersion"

    $bucketOutput = @(& $WranglerCommand r2 bucket list 2>&1 | ForEach-Object { $_.ToString() })
    $exitCode = $LASTEXITCODE
    $bucketPattern = "(?m)^name:\s+$([regex]::Escape($Bucket))\s*$"
    if ($exitCode -ne 0 -or ($bucketOutput -join "`n") -notmatch $bucketPattern) {
        throw "R2 bucket '$Bucket' の事前確認に失敗しました: $($bucketOutput -join ' ')"
    }
    Write-Host "R2 bucket: $Bucket"
}

function Assert-CompiledAvaloniaResources {
    param([string]$AssemblyPath)
    if (-not (Test-Path -LiteralPath $AssemblyPath -PathType Leaf)) {
        throw "XAML 検証対象の中間アセンブリがありません: $AssemblyPath"
    }
    $stream = [IO.File]::OpenRead($AssemblyPath)
    $pe = $null
    try {
        $pe = [System.Reflection.PortableExecutable.PEReader]::new($stream)
        $reader = [System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
        $resources = @($reader.ManifestResources | ForEach-Object {
            $reader.GetString($reader.GetManifestResource($_).Name)
        })
        $compiledTypes = @($reader.TypeDefinitions | Where-Object {
            $reader.GetString($reader.GetTypeDefinition($_).Namespace) -eq 'CompiledAvaloniaXaml'
        })
        if ($resources -notcontains '!AvaloniaResources' -or $compiledTypes.Count -eq 0) {
            throw "コンパイル済み XAML が欠落しています。署名・配信を中止します: $AssemblyPath"
        }
        Write-Host '  ✅ コンパイル済み XAML / Avalonia リソース'
    }
    finally {
        if ($pe) { $pe.Dispose() }
        $stream.Dispose()
    }
}

function Invoke-Wrangler {
    param([Parameter(ValueFromRemainingArguments = $true)][string[]]$Arguments)
    & $WranglerCommand @Arguments
}

Write-Host '== プリフライト ==' -ForegroundColor Cyan
if (-not ${env:ProgramFiles(x86)}) {
    ${env:ProgramFiles(x86)} = 'C:\Program Files (x86)'
}
# 一部の非対話実行環境ではOS環境変数が欠落し、Native AOTがWindows間の
# publishまでCross-OSと誤判定するため、Windows標準値を補完する。
if (-not $env:OS) {
    $env:OS = 'Windows_NT'
}
$vsInstallerDir = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer'
if ($env:PATH -notlike "*$vsInstallerDir*") {
    $env:PATH = "$env:PATH;$vsInstallerDir"
}
$env:DOTNET_ROLL_FORWARD = 'Major'
$NativeCompilerBasePath = $env:PATH

$versionNode = ([xml](Get-Content 'Directory.Build.props' -Raw)).SelectSingleNode('/Project/PropertyGroup/Version')
$version = if ($versionNode) { $versionNode.InnerText.Trim() } else { $null }
if (-not $version) { throw 'Directory.Build.props からバージョンを取得できませんでした' }
Write-Host "バージョン: $version"
$WorkDir = Join-Path (Join-Path $RepoRoot 'local-release') $version
$ArtifactsDir = Join-Path $WorkDir 'artifacts'
# 配信確認用のダウンロードはリポジトリ外の一時領域へ置く。
if (-not $VerificationRoot) {
    $VerificationRoot = Join-Path ([IO.Path]::GetTempPath()) ('Codex\Kiriha\release-' + [Guid]::NewGuid().ToString('N'))
}
$VerificationRoot = [IO.Path]::GetFullPath($VerificationRoot)
$WranglerToolDir = Join-Path $VerificationRoot "tools\wrangler-$WranglerVersion"
$WranglerCommand = Join-Path $WranglerToolDir 'node_modules\.bin\wrangler.cmd'

if (-not $UploadOnly -or $PreflightOnly) {
    $cert = Get-ChildItem Cert:\CurrentUser\My |
        Where-Object { $_.Subject -like "CN=$CertSubjectName*" -and $_.NotAfter -gt (Get-Date) }
    if (-not $cert) {
        throw '署名証明書が見つかりません。SimplySign Desktop へログインしてください。'
    }
    Write-Host "署名証明書: $($cert.Subject) (期限 $($cert.NotAfter.ToString('yyyy-MM-dd')))"

    # Velopack (vpk) は常に最新安定版を使う (ゆろ君ルール): NuGet から実行時に最新を解決して pin する
    $VpkVersion = (Invoke-RestMethod 'https://api.nuget.org/v3-flatcontainer/vpk/index.json' -TimeoutSec 30).versions |
        Where-Object { $_ -notmatch '-' } | Select-Object -Last 1
    if (-not $VpkVersion) { throw 'vpk の最新安定版バージョンの取得に失敗しました (NuGet API)' }
    Write-Host "vpk 最新安定版: $VpkVersion"

    $vpkInstalled = (dotnet tool list --global | Select-String -SimpleMatch 'vpk') -match [regex]::Escape($VpkVersion)
    if (-not $vpkInstalled) {
        dotnet tool uninstall --global vpk 2>$null | Out-Null
        Invoke-Native 'vpk のインストール' { dotnet tool install --global vpk --version $VpkVersion }
    }
    Write-Host "vpk: $VpkVersion"
}

# Cloudflare トークン (アップロード時のみ必要)
# zone 解決もここで行う: トークンに zone:read / cache purge 権限が無い場合に
# R2 アップロード後の途中失敗 (新ファイルだけ R2 に乗ってパージ・クリーンアップが
# 走らない半端なリリース) を避け、何もアップロードしていない時点で fail fast する
if (-not $SkipUpload) {
    $secrets = Get-Content $SecretsPath -Raw | ConvertFrom-Json
    if (-not $secrets.cloudflare.api_token) { throw "secrets.json に cloudflare.api_token が見つかりません" }
    $env:CLOUDFLARE_API_TOKEN = $secrets.cloudflare.api_token
    $env:CLOUDFLARE_ACCOUNT_ID = $AccountId

    $cfHeaders = @{ Authorization = "Bearer $($env:CLOUDFLARE_API_TOKEN)" }
    $zoneResp = Invoke-RestMethod -Uri "https://api.cloudflare.com/client/v4/zones?name=$ZoneName" -Headers $cfHeaders -TimeoutSec 30
    if (-not $zoneResp.success -or @($zoneResp.result).Count -eq 0) { throw "Cloudflare zone '$ZoneName' の取得に失敗しました (トークンの zone:read 権限を確認してください)" }
    $zoneId = $zoneResp.result[0].id
    Write-Host "Cloudflare zone: $ZoneName ($zoneId)"
    Initialize-Wrangler
}

if ($PreflightOnly) {
    $ReleaseStopwatch.Stop()
    Write-Host ("✅ リリース事前確認完了 ({0:N1} 秒)" -f $ReleaseStopwatch.Elapsed.TotalSeconds) -ForegroundColor Green
    return
}

if ($UploadOnly -and $SkipUpload) { throw 'UploadOnly と SkipUpload は同時に指定できません' }
if (-not $UploadOnly -and (Test-Path $ArtifactsDir) -and (Get-ChildItem $ArtifactsDir -File)) {
    throw '署名済み成果物があります。確認済みの配信再開には -UploadOnly を指定してください。'
}
New-Item -ItemType Directory -Path $ArtifactsDir -Force | Out-Null

$publishPlans = @(
foreach ($runtime in $Runtimes) {
    $config = $RuntimeMatrix[$runtime]
    if (-not $config) { throw "未対応のRuntimeIdentifierです: $runtime" }
    [pscustomobject]@{
        Runtime          = $runtime
        PlatformTarget   = $config.PlatformTarget
        Channel          = $config.Channel
        PublishDir       = Join-Path $VerificationRoot "publish-$runtime"
        BuildArtifactsDir = Join-Path $VerificationRoot "build-$runtime"
    }
})

if (-not $UploadOnly) {
$publishStageTimer = [System.Diagnostics.Stopwatch]::StartNew()
foreach ($plan in $publishPlans) {
    # component ID に依存せず、インストール済みの開発環境を対象 CPU ごとに読み込む。
    Initialize-NativeCompiler $plan.Runtime
    Write-Host "== publish: $($plan.Runtime) ==" -ForegroundColor Cyan
    Invoke-Native "dotnet publish ($($plan.Runtime))" {
        dotnet publish src/Kiriha/Kiriha.csproj -c Release -r $plan.Runtime `
            -p:PlatformTarget=$($plan.PlatformTarget) -p:IlcUseEnvironmentalTools=true -o $plan.PublishDir `
            --artifacts-path $plan.BuildArtifactsDir
    }
    Assert-CompiledAvaloniaResources (Join-Path $plan.BuildArtifactsDir "obj/Kiriha/release_$($plan.Runtime)/Kiriha.dll")
}
$publishStageTimer.Stop()
Write-Host ("  ⏱️  publish 全体: {0:N1} 秒" -f $publishStageTimer.Elapsed.TotalSeconds)

foreach ($plan in $publishPlans) {
    if (-not (Test-Path (Join-Path $plan.PublishDir 'Kiriha.exe'))) {
        throw "Kiriha.exe がpublish出力にありません: $($plan.Runtime)"
    }

    # README.txt 生成 (Markdown 記法を簡易除去してプレーンテキスト化)
    $content = Get-Content 'README.md' -Raw -Encoding utf8
    $content = $content -replace '!\[.*?\]\(.*?\)\r?\n?', ''
    $content = $content -replace '<img[^>]*/?>\r?\n?', ''
    $content = $content -replace '\[([^\]]+)\]\(([^\)]+)\)', '$1 ($2)'
    $content = $content -replace '(?m)^#{1,6}\s+', ''
    $content = $content -replace '\*\*([^*]+)\*\*', '$1'
    $content = $content -replace '`([^`]+)`', '$1'
    $content = $content -replace '(?m)^\| .+\|$', ''
    $content = $content -replace '(?m)^\|[-: ]+\|$', ''
    $content = $content -replace '(?m)^>\s*', ''
    $content = $content -replace '\r?\n{3,}', "`n`n"
    [System.IO.File]::WriteAllText((Join-Path $plan.PublishDir 'README.txt'), $content.Trim(), [System.Text.Encoding]::UTF8)

    Write-Host "== vpk pack + 署名: $($plan.Runtime) ==" -ForegroundColor Cyan
    Invoke-Native "vpk pack ($($plan.Runtime))" {
        vpk pack `
            --packId Kiriha `
            --packVersion $version `
            --packTitle 'Kiriha' `
            --packAuthors 'Kagayoi' `
            --mainExe Kiriha.exe `
            --icon (Join-Path 'src' 'Kiriha' 'icon' 'app.ico') `
            --packDir $plan.PublishDir `
            --outputDir $ArtifactsDir `
            --channel $plan.Channel `
            --shortcuts 'StartMenuRoot,Desktop' `
            --signParams $SignParams
    }
    Protect-SetupUserData $plan
}

}
foreach ($plan in $publishPlans) {
    $manifestPath = Join-Path $ArtifactsDir "releases.$($plan.Channel).json"
    if (-not (Test-Path $manifestPath)) { throw "配信 manifest がありません: $manifestPath" }
    $manifest = Get-Content $manifestPath -Raw | ConvertFrom-Json
    if (-not $manifest.Assets -or @($manifest.Assets | Where-Object { $_.Version -ne $version }).Count -ne 0) {
        throw "manifest の版が一致しません: $manifestPath"
    }
    foreach ($asset in $manifest.Assets) {
        if ([IO.Path]::GetFileName($asset.FileName) -ne $asset.FileName) { throw 'パッケージ名にパスが含まれています' }
        $packagePath = Join-Path $ArtifactsDir $asset.FileName
        if (-not (Test-Path $packagePath) -or (Get-Item $packagePath).Length -ne $asset.Size -or
            (Get-FileHash $packagePath -Algorithm SHA256).Hash -ne $asset.SHA256) {
            throw "パッケージのサイズまたはハッシュが一致しません: $packagePath"
        }
        Assert-PackagePayload $packagePath $plan.Runtime 'lib/app/'
    }
    $portablePath = Join-Path $ArtifactsDir "Kiriha-$($plan.Channel)-Portable.zip"
    Assert-PackagePayload $portablePath $plan.Runtime 'current/'
    if (-not (Test-Path (Join-Path $ArtifactsDir "Kiriha-$($plan.Channel)-Setup.exe"))) {
        throw "インストーラーがありません: $($plan.Channel)"
    }
}
Write-Host '== 署名検証 ==' -ForegroundColor Cyan
foreach ($exe in Get-ChildItem $ArtifactsDir -Filter '*.exe') {
    $signature = Get-AuthenticodeSignature $exe.FullName
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notlike "CN=$CertSubjectName*") {
        throw "署名検証に失敗しました: $($exe.Name) ($($signature.Status))"
    }
    Write-Host "  ✅ $($exe.Name)"
}

$verifiedPath = Join-Path $WorkDir 'verified-artifacts.json'
$verifiedFiles = @(Get-ChildItem $ArtifactsDir -File | Sort-Object Name | ForEach-Object {
    [pscustomobject]@{ name = $_.Name; size = $_.Length; sha256 = (Get-FileHash $_.FullName -Algorithm SHA256).Hash }
})
if ($UploadOnly) {
    if (-not (Test-Path $verifiedPath)) { throw '署名付き事前検証の記録がありません' }
    $verified = Get-Content $verifiedPath -Raw | ConvertFrom-Json
    if ($verified.version -ne $version -or ($verified.runtimes -join ',') -ne ($Runtimes -join ',') -or
        (ConvertTo-Json -InputObject $verified.files -Compress) -ne (ConvertTo-Json -InputObject $verifiedFiles -Compress)) {
        throw '事前検証後に成果物の版、対象 CPU、ファイル一覧またはハッシュが変わっています'
    }
} else {
    [pscustomobject]@{ version = $version; runtimes = $Runtimes; files = $verifiedFiles } |
        ConvertTo-Json -Depth 5 | Set-Content $verifiedPath -Encoding utf8
}

if ($SkipUpload) {
    $ReleaseStopwatch.Stop()
    Write-Host "`n✅ -SkipUpload 指定のためここで終了。成果物: $ArtifactsDir" -ForegroundColor Green
    Write-Host ("⏱️  合計: {0:N1} 秒" -f $ReleaseStopwatch.Elapsed.TotalSeconds)
    Get-ChildItem $ArtifactsDir | Format-Table Name, @{n='Size(MB)'; e={[math]::Round($_.Length/1MB,1)}}
    return
}

Write-Host '== R2 アップロード ==' -ForegroundColor Cyan
$uploadTimer = [System.Diagnostics.Stopwatch]::StartNew()
$files = Get-ChildItem $ArtifactsDir -File
$orderedFiles = @($files | Where-Object { $_.Name -notlike 'releases.*.json' }) +
    @($files | Where-Object { $_.Name -like 'releases.*.json' })
if ($selectiveUpload) {
    foreach ($name in $UploadFiles) {
        if ($name -notin $orderedFiles.Name) { throw "保存済み成果物にないアップロード対象です: $name" }
    }
}
$uploaded = 0
foreach ($file in $orderedFiles) {
    # 外部から再取得して一致した受理済み成果物は、再開時の送信対象から外す。
    if ($selectiveUpload -and $file.Name -notin $UploadFiles) {
        Write-Host "  = 照合済みのため再送しません: $($file.Name)"
        continue
    }
    Write-Host "  ↑ $($file.Name)"
    Invoke-Native "R2 put ($($file.Name))" {
        Invoke-Wrangler r2 object put "$Bucket/$($file.Name)" `
            --file $file.FullName --remote
    }
    $uploaded++
}
$uploadTimer.Stop()
Write-Host "✅ R2 アップロード完了: $uploaded ファイル"
Write-Host ("  ⏱️  R2 アップロード全体: {0:N1} 秒" -f $uploadTimer.Elapsed.TotalSeconds)

# ---- Cloudflare エッジキャッシュのパージ ----
# 固定名ファイル (Setup.exe / Portable.zip / RELEASES* / releases.*.json / assets.*.json) は
# 毎リリースで中身が変わるのに URL が不変。CDN エッジが旧版を Cache-Control の max-age 分保持するため、
# パージしないと新規ダウンロード・自動更新が旧バージョンを掴む。バージョン付き nupkg は URL が一意
# (旧キャッシュなし) のためパージ不要。
# R2 アップロードは既に成功済みのため、パージ失敗はリリースを止めず warning-and-continue にする
# (CDN は max-age 経過で自然に新版へ追従する)。
Write-Host '== Cloudflare キャッシュパージ ==' -ForegroundColor Cyan
$purgeTimer = [System.Diagnostics.Stopwatch]::StartNew()
# キャッシュ回避付き GET で内容を先に照合し、旧内容の残存を確認できた URL だけパージする。
# 取得不能は stale の証拠ではないため、この時点ではパージせず後段の配信確認で失敗させる。
$cacheCheckDir = Join-Path $VerificationRoot 'cache-verification'
New-Item -ItemType Directory -Path $cacheCheckDir -Force | Out-Null
$purgeUrls = @(
    foreach ($file in $orderedFiles | Where-Object { $_.Name -notlike '*.nupkg' }) {
        $url = "$BaseUrl/$($file.Name)"
        $downloadPath = Join-Path $cacheCheckDir $file.Name
        try {
            Invoke-WebRequest -Uri "$url`?verify=$([DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds())" `
                -Headers @{ 'Cache-Control' = 'no-cache' } -OutFile $downloadPath -TimeoutSec 180
            if ((Get-FileHash $downloadPath -Algorithm SHA256).Hash -ne (Get-FileHash $file.FullName -Algorithm SHA256).Hash) {
                $url
            }
        } catch {
            Write-Warning "キャッシュ事前照合を完了できませんでした: $($file.Name)"
        }
    }
)
if ($purgeUrls.Count -gt 0) {
    try {
        # purge_cache は 1 リクエストあたり最大 30 URL までのため分割送信する
        for ($i = 0; $i -lt $purgeUrls.Count; $i += 30) {
            $batch = $purgeUrls[$i..[Math]::Min($i + 29, $purgeUrls.Count - 1)]
            $purgeBody = ConvertTo-Json -InputObject @{ files = $batch } -Compress
            $purgeResp = Invoke-RestMethod -Method Post -Uri "https://api.cloudflare.com/client/v4/zones/$zoneId/purge_cache" `
                -Headers $cfHeaders -ContentType 'application/json' -Body $purgeBody -TimeoutSec 30
            if (-not $purgeResp.success) { throw "Cloudflare キャッシュパージに失敗しました: $($purgeResp.errors | ConvertTo-Json -Compress)" }
        }
        Write-Host "  ✅ パージ: $($purgeUrls.Count) URL"
        $purgeUrls | ForEach-Object { Write-Host "     $_" }
    } catch {
        Write-Warning "  Cloudflare キャッシュパージに失敗しました（アップロード済みリリースには影響なし、max-age 経過で自然反映されます）— $($_.Exception.Message)"
    }
} else {
    Write-Host '  パージ対象なし'
}
$purgeTimer.Stop()
Write-Host ("  ⏱️  キャッシュパージ: {0:N1} 秒" -f $purgeTimer.Elapsed.TotalSeconds)

Write-Host '== 配信確認 ==' -ForegroundColor Cyan
$verificationTimer = [System.Diagnostics.Stopwatch]::StartNew()
$verifyDir = Join-Path $VerificationRoot 'remote-verification'
New-Item -ItemType Directory -Path $verifyDir -Force | Out-Null
foreach ($runtime in $Runtimes) {
    $channel = $RuntimeMatrix[$runtime].Channel
    $manifestName = "releases.$channel.json"
    $localManifest = Join-Path $ArtifactsDir $manifestName
    if (-not (Test-Path $localManifest)) { throw "$manifestName が生成されませんでした" }
    $remoteManifest = Join-Path $verifyDir $manifestName
    $response = Invoke-WebRequest -Uri "$BaseUrl/$manifestName`?verify=$([DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds())" `
        -Headers @{ 'Cache-Control' = 'no-cache' } -OutFile $remoteManifest -PassThru -TimeoutSec 30
    if ($response.StatusCode -ne 200) { throw "releases.$channel.json の配信確認に失敗しました" }
    $localManifestHash = (Get-FileHash $localManifest -Algorithm SHA256).Hash
    $remoteManifestHash = (Get-FileHash $remoteManifest -Algorithm SHA256).Hash
    if ($localManifestHash -ne $remoteManifestHash) { throw "$manifestName の配信内容がローカル成果物と一致しません" }

    $manifest = Get-Content $remoteManifest -Raw | ConvertFrom-Json
    foreach ($asset in $manifest.Assets) {
        if ($asset.Version -ne $version) { throw "$manifestName のバージョンが不正です: $($asset.Version)" }
        $remoteAsset = Join-Path $verifyDir $asset.FileName
        Invoke-WebRequest -Uri "$BaseUrl/$($asset.FileName)" -OutFile $remoteAsset -TimeoutSec 180
        if ((Get-Item $remoteAsset).Length -ne [long]$asset.Size) { throw "$($asset.FileName) のサイズが一致しません" }
        if ((Get-FileHash $remoteAsset -Algorithm SHA256).Hash -ne $asset.SHA256) { throw "$($asset.FileName) のSHA256が一致しません" }
    }
    Write-Host "  ✅ ${manifestName}: version/hash/size"
}

foreach ($setup in Get-ChildItem $ArtifactsDir -Filter '*-Setup.exe') {
    $remoteSetup = Join-Path $verifyDir $setup.Name
    Invoke-WebRequest -Uri "$BaseUrl/$($setup.Name)" -OutFile $remoteSetup -TimeoutSec 180
    if ((Get-FileHash $setup.FullName -Algorithm SHA256).Hash -ne (Get-FileHash $remoteSetup -Algorithm SHA256).Hash) {
        throw "$($setup.Name) の配信内容がローカル成果物と一致しません"
    }
    $remoteSignature = Get-AuthenticodeSignature $remoteSetup
    if ($remoteSignature.Status -ne 'Valid' -or $remoteSignature.SignerCertificate.Subject -notlike "CN=$CertSubjectName*") {
        throw "$($setup.Name) の配信後署名検証に失敗しました"
    }
    Write-Host "  ✅ $($setup.Name): SHA256/署名"
}
$verificationTimer.Stop()
Write-Host ("  ⏱️  配信確認全体: {0:N1} 秒" -f $verificationTimer.Elapsed.TotalSeconds)

# ---- 旧バージョン成果物のクリーンアップ ----
# ローカル artifacts と R2 上の全公開 manifest が参照するファイルを保護し、
# R2 上のバージョン付き成果物は直近 2 版を保持する。それより古い版だけを削除し、
# バージョン文字列を含まない固定ファイル名は保持する。
Write-Host '== 旧バージョン成果物クリーンアップ ==' -ForegroundColor Cyan
$cleanupTimer = [System.Diagnostics.Stopwatch]::StartNew()
$keep = @{}
$manifests = Get-ChildItem $ArtifactsDir -Filter 'releases.*.json'
if (-not $manifests) { throw 'artifacts に releases.*.json が見つかりません' }
foreach ($m in $manifests) {
    foreach ($asset in (Get-Content $m.FullName -Raw | ConvertFrom-Json).Assets) {
        if ($asset.FileName) { $keep[$asset.FileName] = $true }
    }
}

$api = "https://api.cloudflare.com/client/v4/accounts/$AccountId/r2/buckets/$Bucket"
$headers = @{ Authorization = "Bearer $($env:CLOUDFLARE_API_TOKEN)" }

$allKeys = [System.Collections.Generic.List[string]]::new()
$cursor = ''
while ($true) {
    $uri = "$api/objects?per_page=1000" + $(if ($cursor) { "&cursor=$cursor" })
    $resp = Invoke-RestMethod -Uri $uri -Headers $headers -TimeoutSec 30
    foreach ($obj in $resp.result) { $allKeys.Add($obj.key) }
    # 全件 1 ページに収まると result_info が省略される (StrictMode 下では直接参照が throw)
    $info = $resp.PSObject.Properties['result_info']
    if (-not $info -or -not $info.Value) { break }
    $truncated = $info.Value.PSObject.Properties['is_truncated']
    if (-not $truncated -or -not $truncated.Value) { break }
    $cursorProp = $info.Value.PSObject.Properties['cursor']
    $cursor = if ($cursorProp) { $cursorProp.Value } else { '' }
    if (-not $cursor) { break }
}

# 今回更新しなかった CPU / チャネルの参照も、削除候補を作る前に保護する。
# 取得・解析に失敗した場合は throw し、参照が不明なまま削除へ進まない。
foreach ($manifestKey in $allKeys | Where-Object { $_ -match '^releases\.[^/]+\.json$' }) {
    $encodedManifest = [uri]::EscapeDataString($manifestKey)
    $response = Invoke-WebRequest -Uri "$BaseUrl/$encodedManifest`?cleanup=$([DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds())" `
        -Headers @{ 'Cache-Control' = 'no-cache' } -TimeoutSec 30
    if ($response.StatusCode -ne 200) { throw "$manifestKey の取得に失敗したため、旧成果物を削除しません" }
    $remoteManifest = $response.Content | ConvertFrom-Json
    $assetsProperty = $remoteManifest.PSObject.Properties['Assets']
    if (-not $assetsProperty -or $assetsProperty.Value -isnot [array]) {
        throw "$manifestKey の Assets が不正なため、旧成果物を削除しません"
    }
    foreach ($asset in $assetsProperty.Value) {
        $fileNameProperty = if ($null -ne $asset) { $asset.PSObject.Properties['FileName'] } else { $null }
        if (-not $fileNameProperty -or $fileNameProperty.Value -isnot [string] -or
            [string]::IsNullOrWhiteSpace($fileNameProperty.Value)) {
            throw "$manifestKey の FileName が不正なため、旧成果物を削除しません"
        }
        $keep[$fileNameProperty.Value] = $true
    }
}
Write-Host "  manifest 参照による保護対象: $($keep.Count) 件"

# 全プロジェクト共通の保持ポリシー: 直近 2 バージョン。
# 旧実装は '*.nupkg' だけを削除対象にしていたため、バージョン付きの配布物
# (zip / deb / rpm / AppImage 等) が R2 に永久に溜まっていた (Ferry で 351 個 7.2GB)。
$KeepVersionCount = 2
$versionPattern = '(\d+\.\d+\.\d+)'
$allVersions = @(
    $allKeys | ForEach-Object {
        $m = [regex]::Match($_, $versionPattern)
        if ($m.Success) { $m.Groups[1].Value }
    } | Sort-Object -Property { [version]$_ } -Unique
)
$keepVersions = @($allVersions | Select-Object -Last $KeepVersionCount)
Write-Host "  保持バージョン: $($keepVersions -join ', ') (全 $($allVersions.Count) 世代)"

$toDelete = $allKeys | Where-Object {
    # manifest が参照するファイルは絶対保持 (消すと自動更新が壊れる)
    if ($keep.ContainsKey($_)) { return $false }
    # 固定ファイル名はバージョン文字列を含まない = 毎リリース上書きなので保持
    $m = [regex]::Match($_, $versionPattern)
    if (-not $m.Success) { return $false }
    return $keepVersions -notcontains $m.Groups[1].Value
}
if (-not $toDelete) {
    Write-Host '  ✅ 削除対象なし'
} else {
    $deleted = 0; $failed = 0
    foreach ($key in $toDelete) {
        $encoded = [uri]::EscapeDataString($key)
        try {
            Invoke-RestMethod -Method Delete -Uri "$api/objects/$encoded" -Headers $headers -TimeoutSec 30 | Out-Null
            Write-Host "  🗑️  $key"
            $deleted++
        } catch {
            Write-Warning "  削除失敗: $key — $($_.Exception.Message)"
            $failed++
        }
    }
    Write-Host "  🧹 クリーンアップ: $deleted 削除 / $failed 失敗"
    # 全件失敗は token 権限等の異常なので fail (一部失敗は次回リリースで再試行される)
    if ($failed -gt 0 -and $deleted -eq 0) { throw '旧 nupkg の削除がすべて失敗しました。API token の権限を確認してください。' }
}
$cleanupTimer.Stop()
Write-Host ("  ⏱️  旧成果物クリーンアップ: {0:N1} 秒" -f $cleanupTimer.Elapsed.TotalSeconds)

$ReleaseStopwatch.Stop()
Write-Host "`n🎉 リリース完了: v$version → $BaseUrl" -ForegroundColor Green
Write-Host ("⏱️  合計: {0:N1} 秒" -f $ReleaseStopwatch.Elapsed.TotalSeconds)
