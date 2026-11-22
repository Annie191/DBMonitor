using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DBMonitor.Licensing;

public static class ProductIdentity
{
    public const string Product = "dbmonitor";
    public const string Owner = "四川长虹佳华信息产品有限责任公司";
    public const string Statement = "DB Monitor 产品所有权归四川长虹佳华信息产品有限责任公司所有。第三方组件权利归各自权利人所有。";
}
public sealed class LicenseException(string code, string message) : Exception(message) { public string Code { get; } = code; }
public sealed record IssuerPublicKey(string KeyId, string PublicKeyPem);
public sealed record LicenseClaims(int SchemaVersion, string Product, string Owner, Guid LicenseId, string CustomerName,
    Guid InstallationId, string InstallationKeyThumbprint, long LicenseSequence, string LicenseType,
    DateTimeOffset IssuedAtUtc, DateTimeOffset NotBeforeUtc, DateTimeOffset? ExpiresAtUtc,
    DateTimeOffset? MaintenanceUntilUtc, int MaxInstances, string Edition = "professional", string ValidationMode = "offline");
public sealed record ActivationRequest(int SchemaVersion, string Product, Guid RequestId, Guid InstallationId,
    string PublicKeyPem, string InstallationKeyThumbprint, DateTimeOffset CreatedAtUtc, DateTimeOffset TrialEndsAtUtc, string Proof, long LastLicenseSequence = 0);

public static class LicenseFormat
{
    public const int MaxFileBytes = 16384;
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    public static string Write<T>(T value) => JsonSerializer.Serialize(value, Json);
    public static T Read<T>(string value)
    {
        if (Encoding.UTF8.GetByteCount(value) > MaxFileBytes) throw Error("file_too_large", "授权文件超过 16 KiB。");
        try { using var document = JsonDocument.Parse(value); Unique(document.RootElement); return JsonSerializer.Deserialize<T>(value, Json) ?? throw new JsonException(); }
        catch (JsonException) { throw Error("invalid_format", "文件格式不正确，或包含重复/不支持的字段。"); }
    }
    static void Unique(JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.Object) { var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase); foreach (var p in e.EnumerateObject()) { if (!names.Add(p.Name)) throw new JsonException(); Unique(p.Value); } }
        else if (e.ValueKind == JsonValueKind.Array) foreach (var v in e.EnumerateArray()) Unique(v);
    }
    public static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    public static byte[] Decode(string value)
    {
        if (value.Length == 0 || value.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))) throw Error("invalid_format", "授权编码不正确。");
        try { var bytes = Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/') + new string('=', (4 - value.Length % 4) % 4)); if (Encode(bytes) != value) throw new FormatException(); return bytes; }
        catch (FormatException) { throw Error("invalid_format", "授权编码不正确。"); }
    }
    public static string Thumbprint(ECDsa key) => Convert.ToHexStringLower(SHA256.HashData(key.ExportSubjectPublicKeyInfo()));
    public static ECDsa PublicKey(string pem)
    {
        if(pem is null||!pem.TrimStart().StartsWith("-----BEGIN PUBLIC KEY-----",StringComparison.Ordinal)||pem.Contains("PRIVATE KEY",StringComparison.Ordinal))throw Error("invalid_key","仅接受 P-256 公钥，不能包含私钥。");
        try { var key = ECDsa.Create(); key.ImportFromPem(pem); if (key.ExportParameters(false).Curve.Oid.Value != "1.2.840.10045.3.1.7") { key.Dispose(); throw new CryptographicException(); } return key; }
        catch (Exception e) when (e is CryptographicException or ArgumentException) { throw Error("invalid_key", "公钥格式或算法不正确。"); }
    }
    public static IReadOnlyDictionary<string, string> TrustedKeys()
    {
        using var stream = typeof(LicenseFormat).Assembly.GetManifestResourceStream("DBMonitor.Licensing.issuer-public.json")!;
        using var reader = new StreamReader(stream); var entry = Read<IssuerPublicKey>(reader.ReadToEnd());
        return new Dictionary<string, string> { [entry.KeyId] = entry.PublicKeyPem };
    }
    public static void Validate(LicenseClaims c)
    {
        if (c.SchemaVersion != 1 || c.Product != ProductIdentity.Product || c.Owner != ProductIdentity.Owner || c.Edition != "professional" || c.ValidationMode != "offline") throw Error("unsupported_license", "不支持的产品、版本或授权模式。");
        if (c.LicenseId == Guid.Empty || c.InstallationId == Guid.Empty || string.IsNullOrWhiteSpace(c.CustomerName) || c.CustomerName.Length > 160 || c.CustomerName.Any(char.IsControl) || c.InstallationKeyThumbprint is null || c.InstallationKeyThumbprint.Length != 64 || !c.InstallationKeyThumbprint.All(char.IsAsciiHexDigit) || c.LicenseSequence is < 1 or > 1_000_000_000 || c.MaxInstances is < 1 or > 200) throw Error("invalid_claims", "客户、部署身份、授权序号或实例额度不正确。");
        if (c.IssuedAtUtc.Offset != TimeSpan.Zero || c.NotBeforeUtc.Offset != TimeSpan.Zero || c.ExpiresAtUtc?.Offset is { } o && o != TimeSpan.Zero || c.MaintenanceUntilUtc?.Offset is { } m && m != TimeSpan.Zero || c.IssuedAtUtc.Year < 2020 || c.NotBeforeUtc.Year < 2020) throw Error("invalid_dates", "授权时间必须为有效的 UTC 时间。");
        if (c.LicenseType is not ("subscription" or "perpetual") || c.LicenseType == "subscription" && (c.ExpiresAtUtc is null || c.ExpiresAtUtc <= c.NotBeforeUtc) || c.LicenseType == "perpetual" && c.ExpiresAtUtc is not null) throw Error("invalid_dates", "授权类型与有效期不一致。");
    }
    public static string Sign(LicenseClaims claims, string keyId, ECDsa key)
    {
        Validate(claims); var header = Encode(Encoding.UTF8.GetBytes(Write(new { alg = "ES256", typ = "dbmonitor-license+jws", kid = keyId })));
        var payload = Encode(Encoding.UTF8.GetBytes(Write(claims))); var data = header + "." + payload;
        return data + "." + Encode(key.SignData(Encoding.ASCII.GetBytes(data), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
    }
    sealed record Header(string Alg, string Typ, string Kid);
    public static LicenseClaims Verify(string token, IReadOnlyDictionary<string, string> trustedKeys)
    {
        if (token is null || Encoding.UTF8.GetByteCount(token) > MaxFileBytes) throw Error("invalid_format", "授权文件为空或超过 16 KiB。");
        token = token.Trim(); var parts = token.Split('.'); if (parts.Length != 3) throw Error("invalid_format", "请选择由授权生成工具签发的 .lic 文件。");
        var header = Read<Header>(Encoding.UTF8.GetString(Decode(parts[0])));
        if (header.Alg != "ES256" || header.Typ != "dbmonitor-license+jws" || header.Kid is null || !trustedKeys.TryGetValue(header.Kid, out var pem)) throw Error("untrusted_issuer", "签发方或签名算法不受信任。");
        var signature = Decode(parts[2]); using var key = PublicKey(pem);
        if (signature.Length != 64 || !key.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)) throw Error("invalid_signature", "数字签名校验失败，文件可能被修改。");
        var claims = Read<LicenseClaims>(Encoding.UTF8.GetString(Decode(parts[1]))); Validate(claims); return claims;
    }
    public static void VerifyRequest(ActivationRequest request)
    {
        if (request.SchemaVersion != 1 || request.Product != ProductIdentity.Product || request.RequestId == Guid.Empty || request.InstallationId == Guid.Empty || request.LastLicenseSequence is < 0 or >= 1_000_000_000 || string.IsNullOrEmpty(request.Proof)) throw Error("invalid_request", "部署申请无效。");
        using var key = PublicKey(request.PublicKeyPem);
        if (Thumbprint(key) != request.InstallationKeyThumbprint || !key.VerifyData(Encoding.UTF8.GetBytes(Write(request with { Proof = "" })), Decode(request.Proof), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)) throw Error("invalid_request", "部署申请签名不正确。");
    }
    public static LicenseException Error(string code, string message) => new(code, message);
}
