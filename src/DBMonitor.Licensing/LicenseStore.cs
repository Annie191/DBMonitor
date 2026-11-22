using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace DBMonitor.Licensing;

public sealed record TrialIdentity(Guid InstallationId, string KeyThumbprint, DateTimeOffset StartedAtUtc, DateTimeOffset EndsAtUtc, string Signature);
public sealed record LicenseStatus(string State, bool Allowed, string Reason, Guid InstallationId, DateTimeOffset? TrialStartedAtUtc,
    DateTimeOffset? TrialEndsAtUtc, DateTimeOffset? ExpiresAtUtc, int MaxInstances, int UsedInstances, long Version, LicenseClaims? License,
    string Owner = ProductIdentity.Owner, string Statement = ProductIdentity.Statement)
{
    public object Public() => new { State, Allowed, Reason, TrialStartedAtUtc, TrialEndsAtUtc, ExpiresAtUtc, MaxInstances, UsedInstances, Version, Owner, Statement, type = License?.LicenseType ?? "trial" };
}
public sealed class LicenseStore
{
    readonly string databasePath, keyPath;
    readonly IReadOnlyDictionary<string, string> trustedKeys;
    readonly TimeProvider clock;
    readonly DateTimeOffset processStart;
    readonly long processTick;
    public LicenseStore(string databasePath, IReadOnlyDictionary<string, string>? trustedKeys = null, TimeProvider? clock = null)
    {
        this.databasePath = Path.GetFullPath(databasePath); keyPath = Path.Combine(Path.GetDirectoryName(this.databasePath)!, "license-installation.pem");
        this.trustedKeys = trustedKeys ?? LicenseFormat.TrustedKeys(); this.clock = clock ?? TimeProvider.System;
        processStart = this.clock.GetUtcNow(); processTick = this.clock.GetTimestamp();
    }
    SqliteConnection Open() { var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, DefaultTimeout = 10 }.ToString()); db.Open(); return db; }
    static SqliteCommand Command(SqliteConnection db, SqliteTransaction? tx, string sql, params (string, object?)[] args) { var cmd = db.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = sql; foreach (var (k, v) in args) cmd.Parameters.AddWithValue(k, v ?? DBNull.Value); return cmd; }
    static void Run(SqliteConnection db, SqliteTransaction? tx, string sql, params (string, object?)[] args) { using var c = Command(db, tx, sql, args); c.ExecuteNonQuery(); }
    static string? Get(SqliteConnection db, SqliteTransaction? tx, string name) { using var c = Command(db, tx, "SELECT value FROM license_state WHERE name=$name", ("$name", name)); return c.ExecuteScalar() as string; }
    static void Set(SqliteConnection db, SqliteTransaction? tx, string name, string value) => Run(db, tx, "INSERT INTO license_state VALUES($name,$value) ON CONFLICT(name) DO UPDATE SET value=excluded.value", ("$name", name), ("$value", value));
    static bool Exists(SqliteConnection db, SqliteTransaction? tx) { using var c = Command(db, tx, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='license_state'"); return Convert.ToInt32(c.ExecuteScalar()) == 1; }
    public void Initialize()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!); using var db = Open(); using var tx = db.BeginTransaction();
        if (Exists(db, tx) || File.Exists(keyPath)) throw LicenseFormat.Error("already_initialized", "已存在授权状态或安装身份；请使用原数据或备份，不能重置试用期。");
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
        using (var f = new FileStream(keyPath, options)) { var bytes = Encoding.UTF8.GetBytes(key.ExportPkcs8PrivateKeyPem()); f.Write(bytes); f.Flush(true); }
        Run(db, tx, "CREATE TABLE license_state(name TEXT PRIMARY KEY,value TEXT NOT NULL); CREATE TABLE license_audit(id INTEGER PRIMARY KEY AUTOINCREMENT,time TEXT NOT NULL,actor TEXT NOT NULL,action TEXT NOT NULL,detail TEXT NOT NULL);");
        var now = clock.GetUtcNow(); var trial = new TrialIdentity(Guid.NewGuid(), LicenseFormat.Thumbprint(key), now, now.AddMonths(1), "");
        trial = trial with { Signature = LicenseFormat.Encode(key.SignData(Encoding.UTF8.GetBytes(LicenseFormat.Write(trial)), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)) };
        Set(db, tx, "identity", LicenseFormat.Write(trial)); Set(db, tx, "version", "1"); Set(db, tx, "sequence", "0"); Set(db, tx, "lastSeenUtc", now.ToString("O"));
        Audit(db, tx, "installer", "trial_initialized", trial.EndsAtUtc.ToString("O")); tx.Commit();
    }
    ECDsa InstallationKey() { var key = ECDsa.Create(); try { key.ImportFromPem(File.ReadAllText(keyPath)); return key; } catch { key.Dispose(); throw LicenseFormat.Error("identity_unavailable", "安装身份不可用，请恢复原密钥与授权数据。"); } }
    TrialIdentity Identity(SqliteConnection db, SqliteTransaction? tx)
    {
        var identity = LicenseFormat.Read<TrialIdentity>(Get(db, tx, "identity") ?? "null"); using var key = InstallationKey();
        var raw = Encoding.UTF8.GetBytes(LicenseFormat.Write(identity with { Signature = "" }));
        if (identity.KeyThumbprint != LicenseFormat.Thumbprint(key) || identity.EndsAtUtc != identity.StartedAtUtc.AddMonths(1) || !key.VerifyData(raw, LicenseFormat.Decode(identity.Signature), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)) throw LicenseFormat.Error("identity_invalid", "安装身份或试用记录校验失败。");
        var nonce = RandomNumberGenerator.GetBytes(32); var proof = key.SignData(nonce, HashAlgorithmName.SHA256);
        if (!key.VerifyData(nonce, proof, HashAlgorithmName.SHA256)) throw LicenseFormat.Error("identity_invalid", "安装身份验证失败。"); return identity;
    }
    public LicenseStatus Status(int usedInstances = 0)
    {
        try { if (!File.Exists(databasePath)) return Unavailable("uninitialized", "尚未初始化产品授权。", usedInstances); using var db = Open(); using var tx = db.BeginTransaction(); var result = Status(db, tx, usedInstances); tx.Commit(); return result; }
        catch (Exception e) when (e is LicenseException or CryptographicException or FormatException or IOException or SqliteException) { return Unavailable("invalid", "授权状态异常，请管理员检查授权数据与安装身份。", usedInstances); }
    }
    static LicenseStatus Unavailable(string state, string reason, int used) => new(state, false, reason, Guid.Empty, null, null, null, 0, used, 0, null);
    public LicenseStatus Status(SqliteConnection db, SqliteTransaction? tx, int usedInstances)
    {
        if (!Exists(db, tx)) return Unavailable("uninitialized", "尚未初始化产品授权。", usedInstances);
        var identity = Identity(db, tx); var version = long.Parse(Get(db, tx, "version")!); var now = clock.GetUtcNow();
        var last = DateTimeOffset.Parse(Get(db, tx, "lastSeenUtc")!); var expected = processStart + clock.GetElapsedTime(processTick);
        LicenseClaims? claims = null; var token = Get(db, tx, "license"); if (token is not null) { claims = LicenseFormat.Verify(token, trustedKeys); Binding(claims, identity); }
        var end = claims is null ? identity.EndsAtUtc : claims.ExpiresAtUtc; var max = claims?.MaxInstances ?? 200;
        LicenseStatus Result(string state, bool allow, string reason) => new(state, allow, reason, identity.InstallationId, identity.StartedAtUtc, identity.EndsAtUtc, end, max, usedInstances, version, claims);
        if (now < last.AddMinutes(-5) || (now - expected).Duration() > TimeSpan.FromMinutes(5)) return Result("clock_error", false, "系统时间异常，监控已暂停；请管理员校时并检查授权状态。");
        if (claims is not null && now < claims.NotBeforeUtc) return Result("not_yet_valid", false, "正式授权尚未生效。");
        if (end is not null && now >= end) return Result("expired", false, "授权已到期，性能采集已暂停；历史记录仍可查询。");
        if (usedInstances > max) return Result("over_limit", false, "启用实例超过授权额度，请停用多余实例或导入扩容授权。");
        if (now > last.AddMinutes(1)) Set(db, tx, "lastSeenUtc", now.ToString("O"));
        return claims is null ? Result("trial", true, "一个月离线试用中。") : Result("licensed", true, "离线正式授权有效。");
    }
    static void Binding(LicenseClaims claims, TrialIdentity identity) { if (claims.InstallationId != identity.InstallationId || claims.InstallationKeyThumbprint != identity.KeyThumbprint) throw LicenseFormat.Error("binding_mismatch", "授权文件不属于本平台部署，请使用本机导出的申请重新签发。"); }
    public ActivationRequest Request()
    {
        using var db = Open(); using var tx = db.BeginTransaction(); var identity = Identity(db, tx); using var key = InstallationKey();
        var request = new ActivationRequest(1, ProductIdentity.Product, Guid.NewGuid(), identity.InstallationId, key.ExportSubjectPublicKeyInfoPem(), identity.KeyThumbprint, clock.GetUtcNow(), identity.EndsAtUtc, "", long.Parse(Get(db, tx, "sequence")!));
        return request with { Proof = LicenseFormat.Encode(key.SignData(Encoding.UTF8.GetBytes(LicenseFormat.Write(request)), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)) };
    }
    public LicenseClaims Preview(string token, int usedInstances)
    {
        using var db = Open(); using var tx = db.BeginTransaction(); return Candidate(db, tx, token, usedInstances);
    }
    LicenseClaims Candidate(SqliteConnection db, SqliteTransaction tx, string token, int used)
    {
        var claims = LicenseFormat.Verify(token, trustedKeys); Binding(claims, Identity(db, tx)); var now = clock.GetUtcNow();
        if (claims.NotBeforeUtc > now) throw LicenseFormat.Error("not_yet_valid", "授权尚未生效，请到生效时间后再导入。");
        if (claims.ExpiresAtUtc is not null && claims.ExpiresAtUtc <= now) throw LicenseFormat.Error("expired", "该授权文件已过期。");
        if (claims.MaxInstances < used) throw LicenseFormat.Error("over_limit", $"当前启用了 {used} 个实例，新授权允许 {claims.MaxInstances} 个。请先停用多余实例。");
        var sequence = long.Parse(Get(db, tx, "sequence")!); var current = Get(db, tx, "license");
        if (claims.LicenseSequence < sequence || claims.LicenseSequence == sequence && token.Trim() != current) throw LicenseFormat.Error("old_license", "授权序号不高于已导入版本，请重新签发。");
        return claims;
    }
    public LicenseClaims Import(string token, long expectedVersion, Func<SqliteConnection, SqliteTransaction, int> countInstances, string actor)
    {
        using var db = Open(); using var tx = db.BeginTransaction(); var version = long.Parse(Get(db, tx, "version") ?? "0");
        if (version != expectedVersion) throw LicenseFormat.Error("version_conflict", "授权已被其他管理员更新，请重新校验。");
        var claims = Candidate(db, tx, token, countInstances(db, tx)); if (Get(db, tx, "license") == token.Trim()) return claims;
        Set(db, tx, "license", token.Trim()); Set(db, tx, "sequence", claims.LicenseSequence.ToString()); Set(db, tx, "version", (version + 1).ToString());
        Audit(db, tx, actor, "license_imported", $"{claims.LicenseId}; sequence={claims.LicenseSequence}; maxInstances={claims.MaxInstances}"); tx.Commit(); return claims;
    }
    void Audit(SqliteConnection db, SqliteTransaction tx, string actor, string action, string detail) => Run(db, tx, "INSERT INTO license_audit(time,actor,action,detail) VALUES($time,$actor,$action,$detail)", ("$time", clock.GetUtcNow().ToString("O")), ("$actor", actor), ("$action", action), ("$detail", detail));
    public object AuditHistory()
    {
        using var db = Open(); if (!Exists(db, null)) return Array.Empty<object>(); using var c = Command(db, null, "SELECT time,actor,action,detail FROM license_audit ORDER BY id DESC LIMIT 100"); using var r = c.ExecuteReader(); var rows = new List<object>(); while (r.Read()) rows.Add(new { time = r.GetString(0), actor = r.GetString(1), action = r.GetString(2), detail = r.GetString(3) }); return rows;
    }
}
