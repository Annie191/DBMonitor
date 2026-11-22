using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DBMonitor.Licensing;

namespace DBMonitor.LicenseIssuer;

public sealed class IssuerKeyStore(string? directoryPath = null)
{
    public string DirectoryPath { get; } = Path.GetFullPath(directoryPath ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChanghongJiahua", "DBMonitorLicenseIssuer"));
    string KeyPath => Path.Combine(DirectoryPath, "issuer.key.dpapi");
    static byte[] Entropy => Encoding.UTF8.GetBytes("ChanghongJiahua.DBMonitor.LicenseIssuer.v1");
    public bool Exists => File.Exists(KeyPath);
    public void Create()
    {
        if (Exists) return; Directory.CreateDirectory(DirectoryPath);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256); Save(key, false);
    }
    void Save(ECDsa key, bool replace)
    {
        Directory.CreateDirectory(DirectoryPath); var raw = key.ExportPkcs8PrivateKey();
        var temporary = Path.Combine(DirectoryPath, "issuer-" + Guid.NewGuid().ToString("N") + ".tmp");
        try {
            var encrypted = ProtectedData.Protect(raw, Entropy, DataProtectionScope.CurrentUser);
            using (var f = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { f.Write(encrypted); f.Flush(true); }
            File.Move(temporary, KeyPath, replace);
        }
        finally { CryptographicOperations.ZeroMemory(raw); if (File.Exists(temporary)) File.Delete(temporary); }
    }
    public ECDsa Load()
    {
        var encrypted = IssuerFiles.At("read_signing_key", KeyPath, "无法读取签发密钥，请通过“恢复签发密钥”导入原加密备份", () => File.ReadAllBytes(KeyPath));
        byte[] raw;
        try { raw = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser); }
        catch (CryptographicException error) { throw new IssuerFileException("decrypt_signing_key", KeyPath, "签发密钥存在，但当前 Windows 账号无法解密，或密钥文件已损坏。请使用原账号，或通过“恢复签发密钥”恢复加密备份。", error); }
        try { var key = ECDsa.Create(); key.ImportPkcs8PrivateKey(raw, out var read); if (read != raw.Length) { key.Dispose(); throw new CryptographicException(); } return key; }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }
    public IssuerPublicKey Public()
    {
        using var key = Load(); return new("chj-" + LicenseFormat.Thumbprint(key)[..24], key.ExportSubjectPublicKeyInfoPem());
    }
    public void ExportBackup(string destination, string password)
    {
        if (password.Length < 12) throw new ArgumentException("备份口令至少 12 个字符，请妥善保管。");
        destination = IssuerFiles.SavePath(destination);
        using var key = Load(); var pem = key.ExportEncryptedPkcs8PrivateKeyPem(password, new(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 600000));
        IssuerFiles.At("write_key_backup", destination, "无法保存加密密钥备份", () => { using var f = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None); var bytes = Encoding.UTF8.GetBytes(pem); f.Write(bytes); f.Flush(true); });
    }
    public void RestoreBackup(string source, string password)
    {
        using var key = ECDsa.Create(); key.ImportFromEncryptedPem(File.ReadAllText(source), password);
        var id = "chj-" + LicenseFormat.Thumbprint(key)[..24];
        if (!LicenseFormat.TrustedKeys().TryGetValue(id, out var trusted)) throw new ArgumentException("该备份密钥与此版本产品的签发公钥不匹配。");
        using var publicKey = LicenseFormat.PublicKey(trusted); if (LicenseFormat.Thumbprint(publicKey) != LicenseFormat.Thumbprint(key)) throw new ArgumentException("签发密钥不匹配。");
        Save(key, true);
    }
    public LicenseClaims Issue(ActivationRequest request, string customer, string type, DateTimeOffset start, DateTimeOffset? end, DateTimeOffset? maintenance, int instances, string destination)
    {
        LicenseFormat.VerifyRequest(request); destination = IssuerFiles.SavePath(destination);
        var now = DateTimeOffset.UtcNow; if (start > now) throw new ArgumentException("当前版本请在授权生效后签发/导入，开始时间不能晚于当前时间。");
        if (type == "subscription" && (end is null || end <= now)) throw new ArgumentException("截止时间必须晚于当前时间。");
        using var key = Load(); var publicInfo = Public();
        var lockPath = Path.Combine(DirectoryPath, "issuer.lock");
        using var issuerLock = IssuerFiles.At("lock_issuer", lockPath, "无法打开签发台账，请检查目录权限并关闭其他正在签发的窗口", () => new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
        var ledgerPath = Path.Combine(DirectoryPath, "issued-sequences.json");
        var ledger = IssuerFiles.At("read_ledger", ledgerPath, "无法读取签发序号台账", () => File.Exists(ledgerPath) ? JsonSerializer.Deserialize<Dictionary<string, long>>(File.ReadAllText(ledgerPath))! : []);
        var sequence = Math.Max(ledger.GetValueOrDefault(request.InstallationId.ToString()), request.LastLicenseSequence) + 1;
        var claims = new LicenseClaims(1, ProductIdentity.Product, ProductIdentity.Owner, Guid.NewGuid(), customer.Trim(), request.InstallationId, request.InstallationKeyThumbprint, sequence, type, now, start.ToUniversalTime(), end?.ToUniversalTime(), maintenance?.ToUniversalTime(), instances);
        var token = LicenseFormat.Sign(claims, publicInfo.KeyId, key);
        var pending = Path.Combine(Path.GetDirectoryName(destination)!, ".dbmonitor-" + Guid.NewGuid().ToString("N") + ".tmp");
        try {
            // Test and finish writing the selected output before advancing the issuance sequence.
            IssuerFiles.At("write_license", destination, "无法将授权文件写入所选位置", () => { using var file = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None); file.Write(Encoding.UTF8.GetBytes(token)); file.Flush(true); });
            ledger[request.InstallationId.ToString()] = sequence; var temp = ledgerPath + ".tmp";
            IssuerFiles.At("write_ledger", ledgerPath, "无法保存签发序号，授权文件尚未发布", () => { File.WriteAllText(temp, JsonSerializer.Serialize(ledger)); File.Move(temp, ledgerPath, true); });
            IssuerFiles.At("publish_license", destination, "无法保存授权文件，请重新选择存在且可写的文件夹", () => File.Move(pending, destination));
        } finally { try { if (File.Exists(pending)) File.Delete(pending); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        var auditPath = Path.Combine(DirectoryPath, "issuance-audit.jsonl");
        IssuerFiles.At("write_issuance_audit", auditPath, $"授权文件已生成在 {destination}，但无法写入签发操作记录", () => File.AppendAllText(auditPath, LicenseFormat.Write(new { time = now, claims.LicenseId, claims.InstallationId, claims.CustomerName, claims.LicenseSequence, claims.MaxInstances, claims.ExpiresAtUtc, sha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token))) }) + "\n"));
        return claims;
    }
}
