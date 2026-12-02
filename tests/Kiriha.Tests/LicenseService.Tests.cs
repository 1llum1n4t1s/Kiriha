using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kiriha.Services;
using Microsoft.Win32;
using Xunit;

namespace Kiriha.Tests;

/// <summary>
/// <see cref="LicenseService.Initialize"/> が読む永続化ファイルと、試用開始日の二重記録（trial.dat とレジストリ）。
/// 署名付きキーは秘密鍵が無く作れないため、キーを持たない（試用側の）経路だけを通る。
/// 実ユーザーのデータは <see cref="AppStorageScope"/> で隔離する。
/// </summary>
[Collection(AppStorageCollection.Name)]
public sealed class LicenseServiceTests
{
    [Theory]
    [InlineData("{ 壊れた license JSON")]
    [InlineData("null")]
    public void 壊れたライセンス本体を退避してバックアップから復旧すること(string broken)
    {
        using var scope = new AppStorageScope();
        var statePath = Path.Combine(scope.Directory, "license.json");
        File.WriteAllText(statePath, broken);
        File.WriteAllText(
            statePath + ".bak",
            """{"Key":"recoverable-key","MaxSeenUtc":"2026-01-01T00:00:00.0000000Z"}""");

        LicenseService.Initialize();

        var preserved = Assert.Single(Directory.GetFiles(scope.Directory, "license-*.corrupt.json"));
        Assert.Equal(broken, File.ReadAllText(preserved));
        var restored = JsonSerializer.Deserialize(
            File.ReadAllText(statePath), LicenseJsonContext.Default.PersistedLicense);
        Assert.NotNull(restored);
        Assert.Equal("recoverable-key", restored!.Key);
    }

    [Fact]
    public void 本体が無くバックアップだけ残っていればバックアップから復旧すること()
    {
        using var scope = new AppStorageScope();
        var statePath = Path.Combine(scope.Directory, "license.json");
        File.WriteAllText(
            statePath + ".bak",
            """{"Key":"backup-only-key","MaxSeenUtc":"2026-01-01T00:00:00.0000000Z"}""");

        LicenseService.Initialize();

        Assert.Equal("backup-only-key", ReadPersisted(statePath).Key);
        Assert.Empty(Directory.GetFiles(scope.Directory, "license-*.corrupt.json"));
    }

    [Fact]
    public void 本体もバックアップも壊れていれば退避して空の状態で保存し直すこと()
    {
        using var scope = new AppStorageScope();
        var statePath = Path.Combine(scope.Directory, "license.json");
        File.WriteAllText(statePath, "{ 壊れた本体");
        File.WriteAllText(statePath + ".bak", "{ 壊れたバックアップ");

        LicenseService.Initialize();

        var preserved = Assert.Single(Directory.GetFiles(scope.Directory, "license-*.corrupt.json"));
        Assert.Equal("{ 壊れた本体", File.ReadAllText(preserved));
        Assert.Null(ReadPersisted(statePath).Key);
        Assert.Equal("{ 壊れたバックアップ", File.ReadAllText(statePath + ".bak"));
    }

    /// <summary>読めなかった理由が「壊れている」ではなく I/O の失敗なら、退避も上書きもしない。</summary>
    [Fact]
    public void 本体を開けないだけなら退避も上書きもしないこと()
    {
        using var scope = new AppStorageScope();
        var statePath = Path.Combine(scope.Directory, "license.json");
        const string original = """{"Key":"locked-key","MaxSeenUtc":"2026-01-01T00:00:00.0000000Z"}""";
        File.WriteAllText(statePath, original);

        using (new FileStream(statePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            LicenseService.Initialize();
        }

        Assert.Equal(original, File.ReadAllText(statePath));
        Assert.Empty(Directory.GetFiles(scope.Directory, "license-*.corrupt.json"));
    }

    [Fact]
    public void 記録が無ければ試用を今日から始めてファイルとレジストリへ記録すること()
    {
        using var scope = new AppStorageScope();
        var before = DateTime.UtcNow;

        LicenseService.Initialize();

        var after = DateTime.UtcNow;
        Assert.Equal(LicenseState.Trial, LicenseService.State);
        // 開始日は現在時刻より後に記録されるが、初日の残り日数は試用日数を超えない。
        Assert.Equal(14, LicenseService.TrialDaysLeft);
        var recorded = File.ReadAllText(TrialFile(scope));
        var start = DateTime.Parse(recorded, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        Assert.InRange(start, before, after);
        Assert.Equal(recorded, ReadTrialRegistry());
    }

    [Fact]
    public void ファイルだけに試用開始日があればレジストリへも写すこと()
    {
        using var scope = new AppStorageScope();
        var start = DaysAgo(5);
        File.WriteAllText(TrialFile(scope), start);

        LicenseService.Initialize();

        Assert.Equal(LicenseState.Trial, LicenseService.State);
        Assert.Equal(9, LicenseService.TrialDaysLeft);
        Assert.Equal(start, ReadTrialRegistry());
    }

    [Fact]
    public void レジストリだけに試用開始日があればファイルへも写し期限切れを判定すること()
    {
        using var scope = new AppStorageScope();
        var start = DaysAgo(20);
        WriteTrialRegistry(start);

        LicenseService.Initialize();

        Assert.Equal(LicenseState.TrialExpired, LicenseService.State);
        Assert.Equal(0, LicenseService.TrialDaysLeft);
        Assert.Equal(start, File.ReadAllText(TrialFile(scope)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ファイルとレジストリで食い違えば古い方を両方へ記録すること(bool fileIsOlder)
    {
        using var scope = new AppStorageScope();
        var older = DaysAgo(10);
        var newer = DaysAgo(2);
        File.WriteAllText(TrialFile(scope), fileIsOlder ? older : newer);
        WriteTrialRegistry(fileIsOlder ? newer : older);

        LicenseService.Initialize();

        Assert.Equal(4, LicenseService.TrialDaysLeft);
        Assert.Equal(older, File.ReadAllText(TrialFile(scope)));
        Assert.Equal(older, ReadTrialRegistry());
    }

    [Fact]
    public void 読めない試用ファイルは無視してレジストリの開始日を採用すること()
    {
        using var scope = new AppStorageScope();
        var start = DaysAgo(3);
        File.WriteAllText(TrialFile(scope), "日付ではない");
        WriteTrialRegistry(start);

        LicenseService.Initialize();

        Assert.Equal(11, LicenseService.TrialDaysLeft);
        Assert.Equal(start, File.ReadAllText(TrialFile(scope)));
    }

    /// <summary>ファイルへ記録できない環境でも、レジストリだけで試用の起点を失わない。</summary>
    [Fact]
    public void 試用ファイルへ書けなくても例外を投げずレジストリへ記録すること()
    {
        using var scope = new AppStorageScope();
        Directory.CreateDirectory(TrialFile(scope));

        LicenseService.Initialize();

        Assert.Equal(LicenseState.Trial, LicenseService.State);
        Assert.NotNull(ReadTrialRegistry());
        Assert.True(Directory.Exists(TrialFile(scope)));
    }

    [Fact]
    public void 続けて起動しても試用開始日が変わらないこと()
    {
        using var scope = new AppStorageScope();
        LicenseService.Initialize();
        var first = File.ReadAllText(TrialFile(scope));

        LicenseService.Initialize();

        Assert.Equal(first, File.ReadAllText(TrialFile(scope)));
        Assert.Equal(first, ReadTrialRegistry());
        Assert.Equal(14, LicenseService.TrialDaysLeft);
        Assert.Equal(LicenseState.Trial, LicenseService.State);
    }

    private static string TrialFile(AppStorageScope scope) => Path.Combine(scope.Directory, "trial.dat");

    private static string DaysAgo(int days) => DateTime.UtcNow.AddDays(-days).AddHours(-1).ToString("O");

    private static LicenseService.PersistedLicense ReadPersisted(string path)
    {
        var persisted = JsonSerializer.Deserialize(
            File.ReadAllText(path), LicenseJsonContext.Default.PersistedLicense);
        Assert.NotNull(persisted);
        return persisted!;
    }

    private static string? ReadTrialRegistry()
    {
        using var key = Registry.CurrentUser.OpenSubKey(AppStoragePaths.RegistryPath(@"Software\Kiriha"));
        return key?.GetValue("TrialStart") as string;
    }

    private static void WriteTrialRegistry(string value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(AppStoragePaths.RegistryPath(@"Software\Kiriha"));
        key.SetValue("TrialStart", value);
    }
}

/// <summary>署名付きキーの検証。テスト用に生成した鍵対の公開鍵を渡して、署名の成否と形式の不正を確かめる。</summary>
public sealed class LicenseKeyVerificationTests
{
    private const string Payload = """{"e":"user@example.com","p":"purchase-1","d":"2026-01-01"}""";

    [Fact]
    public void 署名が正しいキーは本文を返して受理されること()
    {
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        var accepted = LicenseService.TryParseAndVerify(
            SignedKey(signer, Payload), [PublicKey(signer)], out var payload);

        Assert.True(accepted);
        Assert.Equal("user@example.com", payload.Email);
        Assert.Equal("purchase-1", payload.PurchaseId);
    }

    [Fact]
    public void 鍵の入れ替えに備えた複数鍵のどれかで通れば受理されること()
    {
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        var accepted = LicenseService.TryParseAndVerify(
            SignedKey(signer, Payload), [PublicKey(other), PublicKey(signer)], out _);

        Assert.True(accepted);
    }

    [Fact]
    public void 別の鍵で署名されたキーは拒否されること()
    {
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        var accepted = LicenseService.TryParseAndVerify(
            SignedKey(signer, Payload), [PublicKey(other)], out var payload);

        Assert.False(accepted);
        Assert.Null(payload.Email);
    }

    [Fact]
    public void 公開鍵が1つも無ければ拒否されること()
    {
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        Assert.False(LicenseService.TryParseAndVerify(SignedKey(signer, Payload), [], out _));
    }

    [Fact]
    public void 署名後に本文を書き換えたキーは拒否されること()
    {
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var genuine = SignedKey(signer, Payload);
        var forged = SignedKey(signer, Payload.Replace("purchase-1", "purchase-2"));
        var signatureOfGenuine = genuine[(genuine.LastIndexOf('.') + 1)..];
        var tampered = forged[..(forged.LastIndexOf('.') + 1)] + signatureOfGenuine;

        Assert.False(LicenseService.TryParseAndVerify(tampered, [PublicKey(signer)], out _));
    }

    [Theory]
    [InlineData("""{"p":"purchase-1"}""")]
    [InlineData("""{"e":"","p":"purchase-1"}""")]
    [InlineData("""{"e":"user@example.com"}""")]
    [InlineData("""{"e":"user@example.com","p":""}""")]
    [InlineData("null")]
    public void 署名は正しくてもメールか購入IDが無い本文は拒否されること(string payloadJson)
    {
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        Assert.False(LicenseService.TryParseAndVerify(SignedKey(signer, payloadJson), [PublicKey(signer)], out _));
    }

    [Theory]
    [InlineData("")]
    [InlineData("OTHER-abc.def")]
    [InlineData("KIRIHA-abc")]
    [InlineData("KIRIHA-a.b.c")]
    [InlineData("KIRIHA-!!!.???")]
    public void 形式が不正なキーは例外を投げず拒否されること(string key)
    {
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        Assert.False(LicenseService.TryParseAndVerify(key, [PublicKey(signer)], out _));
    }

    private static string PublicKey(ECDsa key) => Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());

    private static string SignedKey(ECDsa signer, string payloadJson)
    {
        var bytes = Encoding.UTF8.GetBytes(payloadJson);
        var signature = signer.SignData(bytes, HashAlgorithmName.SHA256);
        return $"KIRIHA-{Base64Url(bytes)}.{Base64Url(signature)}";
    }

    private static string Base64Url(byte[] data)
        => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>失効照会の URL 順次試行。HTTP は差し替えた応答だけを返し、実ネットワークへは出ない。</summary>
public sealed class LicenseRevocationQueryTests
{
    private const string PrimaryUrl = "https://sekisho.kagayoi.com/license/kiriha/check?id=p%2F1";
    private const string FallbackUrl = "https://kiriha.kagayoi.com/license/check?id=p%2F1";

    [Fact]
    public async Task 先頭の照会先が応答すればそこで止まりその結果を返すこと()
    {
        var handler = new StubHandler(_ => Json("""{"valid":false}"""));

        var result = await Query(handler);

        Assert.Equal(new LicenseService.LicenseCheckResponse(false), result);
        Assert.Equal([PrimaryUrl], handler.Requested);
    }

    [Fact]
    public async Task 先頭がHTTP異常なら次の照会先の結果を返すこと()
    {
        var handler = new StubHandler(request => request.RequestUri!.Host == "sekisho.kagayoi.com"
            ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
            : Json("""{"valid":true}"""));

        var result = await Query(handler);

        Assert.Equal(new LicenseService.LicenseCheckResponse(true), result);
        Assert.Equal([PrimaryUrl, FallbackUrl], handler.Requested);
    }

    [Fact]
    public async Task 先頭へ接続できなければ次の照会先の結果を返すこと()
    {
        var handler = new StubHandler(request => request.RequestUri!.Host == "sekisho.kagayoi.com"
            ? throw new HttpRequestException("接続できません")
            : Json("""{"valid":true}"""));

        var result = await Query(handler);

        Assert.Equal(new LicenseService.LicenseCheckResponse(true), result);
        Assert.Equal([PrimaryUrl, FallbackUrl], handler.Requested);
    }

    [Fact]
    public async Task すべての照会先が失敗すればnullを返すこと()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway));

        var result = await Query(handler);

        Assert.Null(result);
        Assert.Equal([PrimaryUrl, FallbackUrl], handler.Requested);
    }

    [Fact]
    public async Task validを含まない応答は判定不能として返すこと()
    {
        var handler = new StubHandler(_ => Json("{}"));

        var result = await Query(handler);

        Assert.Equal(new LicenseService.LicenseCheckResponse(null), result);
    }

    [Fact]
    public async Task 取り消された場合は次の照会先へ進まず例外を伝えること()
    {
        using var cts = new CancellationTokenSource();
        var handler = new StubHandler(_ =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Query(handler, cts.Token));

        Assert.Equal([PrimaryUrl], handler.Requested);
    }

    private static async Task<LicenseService.LicenseCheckResponse?> Query(
        StubHandler handler, CancellationToken ct = default)
    {
        using var http = new HttpClient(handler);
        return await LicenseService.QueryRevocationAsync(http, "p/1", ct);
    }

    private static HttpResponseMessage Json(string body)
        => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Requested { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requested.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(respond(request));
        }
    }
}
