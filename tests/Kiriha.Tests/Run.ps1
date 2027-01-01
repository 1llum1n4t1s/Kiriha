param(
    [string]$Configuration = 'Debug',
    [int]$TimeoutMinutes = 10,
    [switch]$NoRestore
)

$ErrorActionPreference = 'Stop'

$project = Join-Path $PSScriptRoot 'Kiriha.Tests.csproj'
$buildArguments = @('build', $project, '-c', $Configuration)
if ($NoRestore) { $buildArguments += '--no-restore' }
& dotnet @buildArguments | Out-Host
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$evaluateArguments = @('msbuild', $project, "-p:Configuration=$Configuration", '-getProperty:TargetPath')
$evaluated = & dotnet @evaluateArguments
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$testAssembly = $evaluated | Where-Object { $_ -like '*.dll' } | Select-Object -Last 1
if (-not $testAssembly) { throw 'テストの出力先を取得できません' }
$executable = [IO.Path]::ChangeExtension($testAssembly, '.exe')
if (-not [IO.File]::Exists($executable)) { throw "テストの実行ファイルがありません: $executable" }

$groups = [ordered]@{
    window   = @('MainWindowViewModel')
    services = @('RemoteMl', 'SettingsService', 'DirectoryObservationRecovery', 'VideoEnhance', 'PermanentDeleteFlow', 'NulDelete')
}
$shards = [ordered]@{}
$remaining = @()
foreach ($group in $groups.GetEnumerator()) {
    $shards[$group.Key] = @($group.Value | ForEach-Object { '-class'; "Kiriha.Tests.$_*" })
    $remaining += @($group.Value | ForEach-Object { '-class-'; "Kiriha.Tests.$_*" })
}
$shards['remaining'] = $remaining

$deadline = [DateTime]::UtcNow.AddMinutes($TimeoutMinutes)
$runs = @()
$failed = $false
try {
    foreach ($shard in $shards.GetEnumerator()) {
        $start = [Diagnostics.ProcessStartInfo]::new($executable)
        $start.UseShellExecute = $false
        $start.RedirectStandardOutput = $true
        $start.RedirectStandardError = $true
        $start.StandardOutputEncoding = [Text.Encoding]::UTF8
        $start.StandardErrorEncoding = [Text.Encoding]::UTF8
        foreach ($argument in $shard.Value) { $start.ArgumentList.Add($argument) }
        $process = [Diagnostics.Process]::Start($start)
        $runs += [pscustomobject]@{
            Name = $shard.Key
            Process = $process
            Output = $process.StandardOutput.ReadToEndAsync()
            Errors = $process.StandardError.ReadToEndAsync()
        }
    }

    foreach ($run in $runs) {
        $left = [Math]::Max(0, [int]($deadline - [DateTime]::UtcNow).TotalMilliseconds)
        $finished = $run.Process.WaitForExit($left)
        if (-not $finished) {
            $run.Process.Kill($true)
            $run.Process.WaitForExit()
        }
        $output = $run.Output.GetAwaiter().GetResult()
        Write-Host "== $($run.Name)"
        Write-Host $output
        Write-Host $run.Errors.GetAwaiter().GetResult()
        $count = [regex]::Match($output, 'Total: (\d+)')
        if (-not $finished) {
            Write-Host "$($run.Name): $TimeoutMinutes 分以内に終わらなかったため停止しました"
            $failed = $true
        }
        elseif ($run.Process.ExitCode -ne 0) {
            Write-Host "$($run.Name): 終了コード $($run.Process.ExitCode)"
            $failed = $true
        }
        elseif (-not $count.Success -or [int]$count.Groups[1].Value -eq 0) {
            Write-Host "$($run.Name): 実行されたテストがありません"
            $failed = $true
        }
    }
}
finally {
    foreach ($run in $runs) {
        if (-not $run.Process.HasExited) { $run.Process.Kill($true) }
        $run.Process.Dispose()
    }
}

if ($failed) { exit 1 }
