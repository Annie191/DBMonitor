using System.Text.Json;
using DBMonitor.Contracts;
using Microsoft.Data.Sqlite;

namespace DBMonitor.Infrastructure;

public sealed record AgentEngineCapability(string CollectorId, DateTimeOffset ObservedAt, string[] Engines);
public sealed record AgentIngestionPolicy(AgentAssignment Assignment, string[] Engines);

public sealed partial class ControlStore
{
    // An absent header is the legacy SQL Server contract. Unknown names never
    // grant a known engine; versions and heartbeat payloads are not evidence.
    public static string[] ParseEngineDeclaration(string? declaration)
    {
        if (string.IsNullOrWhiteSpace(declaration)) return ["sqlserver"];
        if (declaration.Length > 512) throw new ArgumentException("数据库引擎能力声明过长。");
        var declared = declaration.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return new[] { "sqlserver", "mysql" }.Where(engine => declared.Contains(engine, StringComparer.OrdinalIgnoreCase)).ToArray();
    }

    public AgentEngineCapability RecordEngineCapabilities(string collector, string? declaration)
    {
        var engines = ParseEngineDeclaration(declaration);
        using var db = Open();
        using var tx = db.BeginTransaction();
        var configuration = Read(db, tx);
        var registered = configuration.Collectors.Any(c => c.Id == collector);
        if (Rows(db, tx, "SELECT id FROM collector_retirements WHERE id=$id", ("$id", collector)).Count > 0
            || !registered
                && Rows(db, tx, "SELECT collector_id FROM enrollments WHERE collector_id=$id AND status='pending'", ("$id", collector)).Count == 0)
        {
            throw new ArgumentException("代理不存在或已删除。");
        }
        var previous = Rows(db, tx, "SELECT engines FROM collector_engines WHERE collector_id=$id", ("$id", collector)).FirstOrDefault();
        var changed = previous is null || !JsonSerializer.Deserialize<string[]>((string)previous["engines"]!)!
            .ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(engines);
        var result = new AgentEngineCapability(collector, DateTimeOffset.UtcNow, engines);
        Run(db, tx, "INSERT INTO collector_engines VALUES($id,$time,$engines) ON CONFLICT(collector_id) DO UPDATE SET observed_at=excluded.observed_at,engines=excluded.engines",
            ("$id", collector), ("$time", Time(result.ObservedAt)), ("$engines", JsonSerializer.Serialize(engines)));
        if (registered && changed)
        {
            // Old binaries compare Revision rather than target values. First
            // reports must also invalidate caches predating capability storage.
            // This metadata-only update remains available while licensing pauses
            // collection; it never edits targets, credentials or agent identity.
            var next = configuration with { Revision = checked(configuration.Revision + 1) };
            Run(db, tx, "UPDATE configuration SET json=$json WHERE id=1", ("$json", JsonSerializer.Serialize(next, DBMonitor.Contracts.Wire.Json)));
            Run(db, tx, "INSERT INTO control_audit(time,actor,action,subject,revision) VALUES($time,$actor,'collector_engines_changed',$id,$revision)",
                ("$time", Time(result.ObservedAt)), ("$actor", "agent:" + collector), ("$id", collector), ("$revision", next.Revision));
        }
        tx.Commit();
        return result;
    }

    public IReadOnlyList<AgentEngineCapability> EngineCapabilities()
    {
        using var db = Open();
        return Rows(db, null, "SELECT collector_id,observed_at,engines FROM collector_engines").Select(row =>
            new AgentEngineCapability((string)row["collector_id"]!, DateTimeOffset.Parse((string)row["observed_at"]!),
                JsonSerializer.Deserialize<string[]>((string)row["engines"]!)!)).ToList();
    }

    public AgentIngestionPolicy IngestionPolicy(string collector)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        var configuration = Read(db, tx);
        var row = Rows(db, tx, "SELECT engines FROM collector_engines WHERE collector_id=$id", ("$id", collector)).FirstOrDefault();
        // An Agent with no stored declaration retains the legacy SQL Server
        // contract. Batch headers cannot override the last authenticated report.
        var engines = row is null ? ["sqlserver"] : JsonSerializer.Deserialize<string[]>((string)row["engines"]!)!;
        tx.Commit();
        // Keep the binding scope separate from engine eligibility so an obsolete
        // MySQL target cannot prevent healthy SQL Server data being accepted.
        return new(CreateAssignment(configuration, collector, ["sqlserver", "mysql"]), engines);
    }

    static void ValidateMySqlCollectors(SqliteConnection db, SqliteTransaction tx, ManagedTarget target)
    {
        // Permit disabling even if an Agent was rolled back, and never gate the
        // existing SQL Server management workflow on new capability telemetry.
        if (target.DatabaseType != "mysql" || !target.Enabled) return;
        foreach (var collector in target.Collectors)
        {
            var value = Rows(db, tx, "SELECT engines FROM collector_engines WHERE collector_id=$id", ("$id", collector)).FirstOrDefault();
            if (value is null || !JsonSerializer.Deserialize<string[]>((string)value["engines"]!)!.Contains("mysql"))
            {
                throw new ArgumentException($"代理 {collector} 尚未声明支持 MySQL。请先升级并连接新版 Agent，或改选已声明支持 MySQL 的代理。");
            }
        }
    }
}
