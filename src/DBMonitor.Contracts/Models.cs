using System.Text.Json;

namespace DBMonitor.Contracts;

public sealed record QueryResult(string Name, string Status, int? ErrorNumber, IReadOnlyList<Dictionary<string, object?>> Rows, DateTimeOffset? ObservedAt=null);
public sealed record TargetSnapshot(string Id, string Endpoint, string Kind, bool Connected, DateTimeOffset ObservedAt, double ConnectMilliseconds, int? ErrorNumber, IReadOnlyList<QueryResult> Queries,string? SourceCollectorId=null, SamplingIntervals? Sampling=null,string DatabaseType="sqlserver");
public sealed record SampleBatch(int SchemaVersion, Guid BatchId, string CollectorId, string Mode, DateTimeOffset CollectedAt, IReadOnlyList<TargetSnapshot> Targets);
public sealed record BatchAcknowledgment(bool Acknowledged, Guid BatchId, bool Duplicate, string Mode);
public sealed record LicenseDirective(string State,bool Allowed,string Reason,DateTimeOffset? ValidUntil,long Version);
public sealed record AgentAssignment(long Revision,bool Enabled,int IntervalSeconds,List<SqlTarget> Targets,LicenseDirective? License=null,int SamplingVersion=0,int DatabaseLogVersion=0);
public sealed record AgentHeartbeat(string Host,string Version,long Revision,int Queued,SamplingIntervals? Sampling=null);
public sealed record EnrollmentRequest(string CollectorId,string Host,string Version,string DeviceToken);
public sealed record EnrollmentStatus(string CollectorId,string Status);
public sealed record AgentOptions
{
    public string CollectorId { get; init; } = "";
    public string ReceiverUrl { get; init; } = "";
    public string TokenFile { get; init; } = "";
    public string? EnrollmentCodeFile { get; init; }
    public string? ReceiverCertificateSha256 { get; init; }
    public string DataDirectory { get; init; } = "";
    public int IntervalSeconds { get; init; } = 60;
    public int MaxSpoolMiB { get; init; } = 64;
    public bool ManagedConfiguration { get; init; }
    public List<SqlTarget> Targets { get; init; } = [];
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(CollectorId) || CollectorId.Length > 80 || CollectorId.Contains("REPLACE_", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Invalid CollectorId.");
        if (!Uri.TryCreate(ReceiverUrl, UriKind.Absolute, out var uri) || uri.Scheme != "https" || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) || uri.Host.Contains("REPLACE_", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("ReceiverUrl must use HTTPS without credentials, placeholders, query parameters or fragments.");
        if (!Path.IsPathFullyQualified(TokenFile) || !File.Exists(TokenFile)) throw new ArgumentException("TokenFile must be an existing absolute path.");
        if (EnrollmentCodeFile is not null && (!ManagedConfiguration || !Path.IsPathFullyQualified(EnrollmentCodeFile))) throw new ArgumentException("Enrollment requires managed configuration and an absolute code file path.");
        if (!Path.IsPathFullyQualified(DataDirectory)) throw new ArgumentException("DataDirectory must be absolute.");
        if (IntervalSeconds is < 15 or > 3600 || MaxSpoolMiB is < 1 or > 512) throw new ArgumentException("Sampling/spool settings out of range.");
        if (Targets is null || Targets.Count > 20 || (!ManagedConfiguration&&Targets.Count<1) || Targets.Any(x => x is null) || Targets.Select(x => x.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != Targets.Count) throw new ArgumentException("Require at most 20 unique SQL targets; unmanaged agents require at least one.");
        foreach (var target in Targets) target.Validate();
        if (ReceiverCertificateSha256 is not null && (ReceiverCertificateSha256.Length != 64 || !ReceiverCertificateSha256.All(Uri.IsHexDigit))) throw new ArgumentException("Invalid certificate SHA-256 pin.");
    }
}
public sealed record SqlTarget
{
    // Historical wire type name retained so existing Agent configurations remain valid.
    public string DatabaseType { get; init; } = "sqlserver";
    public string? CredentialRef { get; init; }
    public string Id { get; init; } = "";
    public string Host { get; init; } = "";
    public int Port { get; init; } = 1433;
    public string Database { get; init; } = "master";
    public string Kind { get; init; } = "instance";
    public bool TrustServerCertificate { get; init; }
    public void Validate()
    {
        if (DatabaseType is not ("sqlserver" or "mysql")) throw new ArgumentException("Unsupported database type.");
        if (DatabaseType=="mysql" && (Kind!="instance" || TrustServerCertificate || !CredentialReference.Valid(CredentialRef))) throw new ArgumentException("MySQL requires an instance, verified TLS and a local credential reference.");
        if (DatabaseType=="sqlserver" && CredentialRef is not null) throw new ArgumentException("SQL Server uses Windows service identity.");
        if (string.IsNullOrWhiteSpace(Id) || Id.Length > 80 || string.IsNullOrWhiteSpace(Host) || Host.Length > 253 || Host.Any(c => !(char.IsLetterOrDigit(c) || ".-_:[]".Contains(c))) || Id.Contains("REPLACE_", StringComparison.OrdinalIgnoreCase) || Host.Contains("REPLACE_", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Invalid SQL target ID/host.");
        if (Port is < 1 or > 65535 || string.IsNullOrWhiteSpace(Database) || (Kind != "instance" && Kind != "listener")) throw new ArgumentException("Invalid SQL target port/database/kind.");
    }
}
public static class CredentialReference
{
    public static bool Valid(string? value)=>value is not null && System.Text.RegularExpressions.Regex.IsMatch(value,"^[a-zA-Z0-9][a-zA-Z0-9_-]{0,79}$");
}
public static class Wire
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = false };
    public const int MaxBatchBytes = 1024 * 1024;
}
