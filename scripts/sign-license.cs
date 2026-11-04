using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;

// 手動再発行用。通常の購入時は Worker の /license/issue を使用する。
// dotnet run --project scripts/SignLicense.csproj -- -Email user@example.com -PurchaseId pi_xxxx
if (args.Length != 4)
{
    Console.Error.WriteLine("-Email <メールアドレス> -PurchaseId <購入ID> を指定してください。");
    return 1;
}

var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
for (var index = 0; index < args.Length; index += 2)
{
    if ((!args[index].Equals("-Email", StringComparison.OrdinalIgnoreCase)
        && !args[index].Equals("-PurchaseId", StringComparison.OrdinalIgnoreCase))
        || !parameters.TryAdd(args[index], args[index + 1]))
    {
        Console.Error.WriteLine("-Email と -PurchaseId をそれぞれ一度指定してください。");
        return 1;
    }
}
var email = parameters.GetValueOrDefault("-Email")?.Trim().ToLowerInvariant();
var purchaseId = parameters.GetValueOrDefault("-PurchaseId")?.Trim();
if (string.IsNullOrEmpty(email) || string.IsNullOrEmpty(purchaseId))
{
    Console.Error.WriteLine("メールアドレスと購入IDは空にできません。");
    return 1;
}

const string keyFile = @"D:\Dev\Secret\kiriha-license\signing-key.json";
using var signing = JsonDocument.Parse(File.ReadAllText(keyFile));
using var payloadStream = new MemoryStream();
using (var writer = new Utf8JsonWriter(payloadStream, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
{
    writer.WriteStartObject();
    writer.WriteString("e", email);
    writer.WriteString("p", purchaseId);
    writer.WriteString("d", DateTime.UtcNow.ToString("o"));
    writer.WriteEndObject();
}
var payloadBytes = payloadStream.ToArray();

using var ecdsa = ECDsa.Create();
var privateKeyFields = signing.RootElement.EnumerateObject()
    .Where(property => property.Name.Equals("privateKeyPkcs8", StringComparison.OrdinalIgnoreCase))
    .Take(2).ToArray();
if (privateKeyFields.Length != 1)
{
    Console.Error.WriteLine("鍵JSONには privateKeyPkcs8 を大小文字を問わず一つだけ指定してください。");
    return 1;
}
var privateKey = Convert.FromBase64String(privateKeyFields[0].Value.GetString()!);
try
{
    ecdsa.ImportPkcs8PrivateKey(privateKey, out _);
}
finally
{
    CryptographicOperations.ZeroMemory(privateKey);
}
var signature = ecdsa.SignData(payloadBytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
Console.WriteLine("ライセンスキー:");
Console.WriteLine($"KIRIHA-{Base64Url(payloadBytes)}.{Base64Url(signature)}");
return 0;

static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
