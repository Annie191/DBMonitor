using System.Diagnostics;
using DBMonitor.Contracts;
using MySqlConnector;

namespace DBMonitor.Agent;

public sealed class MySqlCollector(IMySqlQuerySessionFactory factory, DiagnosticLog? log = null) : IDatabaseCollector
{
    public string DatabaseType => "mysql";
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> roles = [];

    static string Key(SqlTarget target) => target.Id + "|" + target.Host + ":" + target.Port;

    public void RetainTargets(IEnumerable<SqlTarget> targets)
    {
        var keep = targets.Select(Key).ToHashSet();
        foreach (var key in roles.Keys)
        {
            if (!keep.Contains(key))
            {
                roles.TryRemove(key, out _);
            }
        }
    }

    public static readonly (string Name, string Sql)[] Queries =
    [
        ("identity", "SELECT @@server_uuid server_uuid,@@hostname server_name,@@hostname physical_host,VERSION() product_version,@@version_comment edition;"),
        ("mysql_status", "SHOW GLOBAL STATUS WHERE Variable_name IN ('Uptime','Threads_connected','Threads_running','Queries','Questions','Connections','Aborted_connects','Bytes_received','Bytes_sent','Innodb_buffer_pool_pages_total','Innodb_buffer_pool_pages_free','Innodb_buffer_pool_reads','Innodb_buffer_pool_read_requests','Innodb_row_lock_current_waits','Innodb_deadlocks');"),
        ("mysql_variables", "SELECT @@max_connections max_connections,@@read_only read_only,@@super_read_only super_read_only,@@gtid_mode gtid_mode;"),
        ("mysql_replication", "SHOW REPLICA STATUS;"),
        ("mysql_databases", "SELECT SCHEMA_NAME name,DEFAULT_CHARACTER_SET_NAME character_set,DEFAULT_COLLATION_NAME collation_name FROM information_schema.SCHEMATA ORDER BY SCHEMA_NAME LIMIT 201;")
    ];

    public async Task<TargetSnapshot> Collect(SqlTarget target, CancellationToken cancellation, SamplingIntervals? sampling = null, bool layered = true)
    {
        target.Validate();
        if (target.DatabaseType != "mysql")
        {
            throw new ArgumentException("MySQL target required.");
        }

        var now = DateTimeOffset.UtcNow;
        var watch = Stopwatch.StartNew();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        budget.CancelAfter(TimeSpan.FromSeconds(12));

        IMySqlQuerySession session;
        try
        {
            session = await factory.Open(target, budget.Token);
        }
        catch (Exception e) when (!cancellation.IsCancellationRequested)
        {
            return new(target.Id, $"{target.Host}:{target.Port}", target.Kind, false, now,
                watch.Elapsed.TotalMilliseconds, Error(e), [], Sampling: sampling, DatabaseType: "mysql");
        }

        await using var owned = session;
        var connect = watch.Elapsed.TotalMilliseconds;
        List<QueryResult> results = [];
        foreach (var query in Queries)
        {
            QueryResult result;
            try
            {
                result = await session.Execute(query.Name, query.Sql, budget.Token);
            }
            catch (Exception e) when (!cancellation.IsCancellationRequested)
            {
                var number = Error(e);
                result = new(query.Name,
                    e is MySqlException && number is 1044 or 1045 or 1142 or 1227 ? "permission_denied"
                        : e is OperationCanceledException ? "query_timeout" : "query_error",
                    number, []);
            }

            result = result with { ObservedAt = DateTimeOffset.UtcNow };
            results.Add(result);
            if (query.Name == "identity" && result.Status == "ok")
            {
                var version = result.Rows.FirstOrDefault()?.GetValueOrDefault("product_version")?.ToString() ?? "";
                if (!VersionSupported(version))
                {
                    results[0] = result with { Status = "unsupported_version", Rows = [] };
                    break;
                }
            }
        }

        var snapshot = new TargetSnapshot(target.Id, $"{target.Host}:{target.Port}", target.Kind, true,
            DateTimeOffset.UtcNow, connect, null, results, Sampling: sampling, DatabaseType: "mysql");
        var variables = MySqlMetrics.Rows(snapshot, "mysql_variables")?.FirstOrDefault();
        var replication = MySqlMetrics.Rows(snapshot, "mysql_replication");
        if (variables is not null && replication is not null)
        {
            var role = $"read_only={MySqlMetrics.Text(variables, "read_only")},channels={replication.Count}";
            var key = Key(target);
            if (roles.TryGetValue(key, out var old) && old != role)
            {
                log?.Emit("mysql_role_changed", "info", target.Id, fields: [("reason", old + " -> " + role)]);
            }
            roles[key] = role;
        }
        return snapshot;
    }

    public static bool VersionSupported(string version) =>
        !version.Contains("MariaDB", StringComparison.OrdinalIgnoreCase)
        && Version.TryParse(version.Split('-')[0], out var v) && v >= new Version(8, 0, 22) && v.Major == 8;

    static int Error(Exception e) => e is MySqlException sql ? sql.Number : e is OperationCanceledException ? -2 : -1;
}
