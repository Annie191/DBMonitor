using System.Globalization;
using System.Text.Json;
using DBMonitor.Contracts;
using DBMonitor.Infrastructure;
using Microsoft.Data.Sqlite;
using DBMonitor.Licensing;

namespace DBMonitor.Portal;

public sealed record PortalTarget(string Id, string Name, string Endpoint, string Kind,string Environment="default",string DatabaseType="sqlserver");
public sealed record PortalSettings(string DatabasePath, string StateDirectory, string CollectorId, string Username, string PasswordHash, string PasswordSalt, int PasswordIterations, List<PortalTarget> Targets,string? ControlDatabasePath=null,string? ReceiverUrl=null,string? ReceiverCertificateSha256=null)
{
    private ControlStore? control;
    private LicenseStore? licensing;
    public LicenseStore Licensing=>licensing??=new LicenseStore(ControlDatabasePath??Path.Combine(Path.GetDirectoryName(DatabasePath)!,"license.db"));
    public LicenseStatus LicenseStatus()=>Licensing.Status(ActiveTargets.Count(t=>t.Kind=="instance"));
    public ControlStore? Control=>ControlDatabasePath is null?null:control??=new ControlStore(ControlDatabasePath){Licensing=Licensing};
    public List<PortalTarget> ActiveTargets=>Control?.Read().Targets.Where(t=>t.Enabled).Select(t=>new PortalTarget(t.Id,t.Name,$"{t.Host}:{t.Port}",t.Kind,t.Environment,t.DatabaseType)).ToList()??Targets;
    public void Validate()
    {
        if (!Path.IsPathFullyQualified(DatabasePath) || !File.Exists(DatabasePath) || !Path.IsPathFullyQualified(StateDirectory) || string.IsNullOrWhiteSpace(CollectorId) || Targets is null || Targets.Select(t => t.Id).Distinct().Count() != Targets.Count) throw new ArgumentException("Invalid portal settings.");
    }
}
public sealed class SnapshotStore(PortalSettings settings, TimeProvider? clock = null)
{
    private SqliteConnection Connection() => new(new SqliteConnectionStringBuilder { DataSource = settings.DatabasePath, Mode = SqliteOpenMode.ReadOnly }.ToString());
    // Read only current backup evidence. Do not serialize or retain all performance,
    // SQL text and deadlock payloads a second time for the backup worker/API.
    public async Task<SampleBatch?> BackupBatch(CancellationToken cancel)
    {
        await using var db=Connection();await db.OpenAsync(cancel);
        using var command=db.CreateCommand();
        var fleet=settings.ControlDatabasePath is not null;
        command.CommandText=fleet?"SELECT payload FROM selected_sources":"SELECT payload FROM batches WHERE collector_id=$collector AND mode='live' ORDER BY collected_at DESC,received_at DESC LIMIT 1";
        command.Parameters.AddWithValue("$collector",settings.CollectorId);
        var expected=settings.ActiveTargets;var targets=new List<TargetSnapshot>();
        await using var reader=await command.ExecuteReaderAsync(cancel);
        while(await reader.ReadAsync(cancel))
        {
            using var document=JsonDocument.Parse(reader.GetString(0));
            var nodes=fleet?new[]{document.RootElement}:document.RootElement.GetProperty("targets").EnumerateArray().ToArray();
            foreach(var node in nodes)
            {
                cancel.ThrowIfCancellationRequested();var header=node.Deserialize<HistoryHeader>(Wire.Json)!;
                if(header.DatabaseType!="sqlserver"||header.Kind!="instance"||!expected.Any(e=>e.Id==header.Id&&e.Endpoint.Equals(header.Endpoint,StringComparison.OrdinalIgnoreCase)))continue;
                var queries=node.GetProperty("queries").EnumerateArray().Where(q=>q.GetProperty("name").GetString() is "identity" or "backup_inventory" or "backup_history" or "backup_jobs" or "backup_running")
                    .Select(q=>q.Deserialize<QueryResult>(Wire.Json)!).ToList();
                targets.Add(new(header.Id,header.Endpoint,header.Kind,header.Connected,header.ObservedAt,0,null,queries,header.SourceCollectorId,header.Sampling));
            }
        }
        return targets.Count==0?null:new(1,Guid.Empty,"@backups","live",targets.Max(t=>t.ObservedAt),targets);
    }
    public async Task<object> Latest(CancellationToken cancel)
    {
        await using var db = Connection();
        await db.OpenAsync(cancel);
        if(settings.Control is not null)
        {
            var expected=settings.ActiveTargets;
            var selected=ControlStore.Rows(db,null,"SELECT payload,received_at FROM selected_sources");
            var snapshots=selected.Select(r=>JsonSerializer.Deserialize<TargetSnapshot>((string)r["payload"]!,Wire.Json)!).Where(t=>expected.Any(e=>e.Id==t.Id&&e.Endpoint.Equals(t.Endpoint,StringComparison.OrdinalIgnoreCase)&&e.Kind==t.Kind&&e.DatabaseType==t.DatabaseType)).ToList();
            var latest=snapshots.Count==0?null:new SampleBatch(1,Guid.Empty,"@fleet","live",snapshots.Max(t=>t.ObservedAt),snapshots);
            return new{generatedAt=DateTimeOffset.UtcNow,collectorId="@fleet",receivedAt=selected.Select(r=>(string)r["received_at"]!).OrderDescending().FirstOrDefault(),batch=latest,expectedTargets=expected,source="live",refreshSeconds=20,staleAfterSeconds=180};
        }
        using var command = db.CreateCommand();
        command.CommandText = "SELECT payload,received_at FROM batches WHERE collector_id=$collector AND mode='live' ORDER BY collected_at DESC,received_at DESC LIMIT 1";
        command.Parameters.AddWithValue("$collector", settings.CollectorId);
        await using var reader = await command.ExecuteReaderAsync(cancel);
        SampleBatch? batch = null;
        string? received = null;
        if (await reader.ReadAsync(cancel)) { batch = JsonSerializer.Deserialize<SampleBatch>(reader.GetString(0), Wire.Json); received = reader.GetString(1); }
        return new { generatedAt = DateTimeOffset.UtcNow, collectorId = settings.CollectorId, receivedAt = received, batch, expectedTargets = settings.Targets, source = "live", refreshSeconds = 20, staleAfterSeconds = 180 };
    }
    public async Task<object> History(string target, int hours, CancellationToken cancel)
    {
        var rangeEnd = (clock ?? TimeProvider.System).GetUtcNow();
        var rangeStart = rangeEnd.AddHours(-hours);
        const int limit = 9000;
        await using var db = Connection();
        await db.OpenAsync(cancel);
        // Keep one consistent view while resolving row IDs and reading their payloads.
        // Retention and new uploads may continue on other WAL connections.
        using var transaction = db.BeginTransaction(deferred: true);
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        var legacy = settings.ControlDatabasePath is null;
        // Sort only IDs and times, never thousands of full JSON snapshots. Legacy batches
        // may contain several targets whose observation order differs from batch order.
        command.CommandText = legacy ? """
            SELECT rowid, (SELECT json_extract(value,'$.observedAt')
                FROM json_each(batches.payload,'$.targets')
                WHERE json_extract(value,'$.id')=$target LIMIT 1)
            FROM batches WHERE collector_id=$collector AND mode='live'
                AND collected_at >= $since AND collected_at <= $until
            ORDER BY collected_at DESC, rowid DESC LIMIT $limit
            """ : """
            SELECT rowid,observed_at FROM canonical_samples
            WHERE target_id=$target AND observed_at >= $since AND observed_at <= $until
            ORDER BY observed_at DESC, rowid DESC LIMIT $limit
            """;
        command.Parameters.AddWithValue("$collector", settings.CollectorId);
        command.Parameters.AddWithValue("$target",target);
        command.Parameters.AddWithValue("$since", rangeStart.AddMinutes(-5).ToString("O"));
        command.Parameters.AddWithValue("$until", rangeEnd.ToString("O"));
        command.Parameters.AddWithValue("$limit", limit + 1);
        var index = new List<(long RowId, DateTimeOffset Time)>();
        var readCount = 0;
        await using (var reader = await command.ExecuteReaderAsync(cancel))
        {
            while (await reader.ReadAsync(cancel))
            {
                cancel.ThrowIfCancellationRequested();
                if (++readCount > limit) break;
                if (!reader.IsDBNull(1)) index.Add((reader.GetInt64(0), DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture)));
            }
        }
        using var payload = db.CreateCommand();
        payload.Transaction = transaction;
        payload.CommandText = legacy ? "SELECT payload FROM batches WHERE rowid=$row" : "SELECT payload FROM canonical_samples WHERE rowid=$row";
        var rowId = payload.Parameters.Add("$row", SqliteType.Integer);
        payload.Prepare();
        var points = new List<HistoryPoint>();
        TargetSnapshot? previous = null;
        foreach (var entry in index.OrderBy(t => t.Time).DistinctBy(t => t.Time))
        {
            cancel.ThrowIfCancellationRequested();
            rowId.Value = entry.RowId;
            var json = (string)(await payload.ExecuteScalarAsync(cancel) ?? throw new InvalidOperationException("History sample disappeared from read snapshot."));
            var sample = ReadHistorySample(json, target, legacy);
            if (sample is null) continue;
            if(settings.ActiveTargets.FirstOrDefault(t=>t.Id==target) is { } configured&&(sample.DatabaseType!=configured.DatabaseType||!sample.Endpoint.Equals(configured.Endpoint,StringComparison.OrdinalIgnoreCase)))continue;
            var seconds = previous is null ? 0 : (sample.ObservedAt - previous.ObservedAt).TotalSeconds;
            var canDelta = AlertEngine.ValidInterval(sample,previous);
            double? batchRate = null, readLatency = null, writeLatency = null, ioMiB = null;
            if (canDelta)
            {
                batchRate = Delta(RateCounter(sample, "Batch Requests/sec"), RateCounter(previous!, "Batch Requests/sec")) / seconds;
                var io = Rows(sample, "file_io_counters");
                var priorIo = Rows(previous!, "file_io_counters");
                string Key(Dictionary<string, object?> r) => Text(r, "database_id") + "/" + Text(r, "file_id");
                var priorByKey = priorIo.GroupBy(Key).ToDictionary(g => g.Key, g => g.First());
                if (io.Count > 0 && io.Select(Key).ToHashSet().SetEquals(priorByKey.Keys))
                {
                    double? SumDelta(string key)
                    {
                        double total = 0;
                        foreach (var row in io)
                        {
                            var delta = Delta(Number(row, key), Number(priorByKey[Key(row)], key));
                            if (delta is null) return null;
                            total += delta.Value;
                        }
                        return total;
                    }
                    var reads = SumDelta("num_of_reads"); var writes = SumDelta("num_of_writes");
                    readLatency = reads > 0 ? SumDelta("io_stall_read_ms") / reads : null;
                    writeLatency = writes > 0 ? SumDelta("io_stall_write_ms") / writes : null;
                    ioMiB = (SumDelta("num_of_bytes_read") + SumDelta("num_of_bytes_written")) / seconds / 1048576;
                }
            }
            if (sample.ObservedAt >= rangeStart && sample.ObservedAt <= rangeEnd)
            {
                if(sample.DatabaseType=="mysql"){
                    points.Add(new(sample.ObservedAt,sample.Connected,null,null,null,null,null,null,null,null,
                        MySqlMetrics.Status(sample,"Threads_connected"),previous?.ObservedAt,sample.Sampling?.PerformanceSeconds??15,
                        MySqlMetrics.Rate(sample,previous,"Queries"),MySqlMetrics.Status(sample,"Uptime"),MySqlMetrics.Status(sample,"Threads_running")));
                }else
                points.Add(new(sample.ObservedAt, sample.Connected, batchRate, readLatency, writeLatency, ioMiB,
                    AlertEngine.Deadlocks(sample, previous),
                    sample.Connected ? Number(Rows(sample, "io_pending").FirstOrDefault(), "oldest_pending_ms") : null,
                    VolumeCapacity.MinimumPercent(sample),
                    sample.Connected ? Number(Rows(sample, "instances").FirstOrDefault(r => r.ContainsKey("physical_memory_in_use_kb")), "physical_memory_in_use_kb") / 1024 : null,
                    sample.Connected ? Counter(sample, "User Connections") : null, previous?.ObservedAt,
                    sample.Sampling?.PerformanceSeconds ?? 60));
            }
            previous = sample;
        }
        transaction.Commit();
        var truncated = readCount > limit;
        return new { targetId = target, hours, points, rangeStart, rangeEnd, truncated,
            summary = HistorySummary.Create(points, rangeStart, rangeEnd, truncated), generatedAt = rangeEnd };
    }
    // SQL text, deadlock graphs, database lists and other unrelated query rows never
    // become retained object graphs. Only two metric snapshots are needed for deltas.
    private static TargetSnapshot? ReadHistorySample(string json, string target, bool legacy)
    {
        using var document = JsonDocument.Parse(json);
        var node = legacy ? document.RootElement.GetProperty("targets").EnumerateArray()
            .FirstOrDefault(t => t.GetProperty("id").GetString() == target) : document.RootElement;
        if (node.ValueKind != JsonValueKind.Object) return null;
        var header = node.Deserialize<HistoryHeader>(Wire.Json)!;
        var queries = node.GetProperty("queries").EnumerateArray()
            .Where(q => q.GetProperty("name").GetString() is "identity" or "instances" or "performance_counters" or "file_io_counters" or "io_pending" or "volume_capacity" or "mysql_status")
            .Select(q => q.Deserialize<QueryResult>(Wire.Json)!).ToList();
        return new(header.Id, header.Endpoint, header.Kind, header.Connected, header.ObservedAt, 0, null,
            queries, header.SourceCollectorId, header.Sampling,header.DatabaseType);
    }
    private sealed record HistoryHeader(string Id, string Endpoint, string Kind, bool Connected,
        DateTimeOffset ObservedAt, string? SourceCollectorId, SamplingIntervals? Sampling,string DatabaseType="sqlserver");
    private static IReadOnlyList<Dictionary<string, object?>> Rows(TargetSnapshot sample, string name) => sample.Queries.FirstOrDefault(q => q.Name == name && SamplingIntervals.Usable(sample,q))?.Rows ?? [];
    private static string? Text(Dictionary<string, object?>? row, string key) => row is not null && row.TryGetValue(key, out var value) && value is not null ? value.ToString()?.Trim() : null;
    private static double? Number(Dictionary<string, object?>? row, string key) => double.TryParse(Text(row, key), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) ? value : null;
    private static double? Counter(TargetSnapshot sample, string name) => Number(Rows(sample, "performance_counters").FirstOrDefault(r => Text(r, "counter_name") == name), "cntr_value");
    private static double? RateCounter(TargetSnapshot sample, string name)
    {
        var row = Rows(sample, "performance_counters").FirstOrDefault(r => Text(r, "counter_name") == name);
        return Number(row, "cntr_type") is 272696576 or 272696320 ? Number(row, "cntr_value") : null;
    }
    private static double? Delta(double? current, double? previous) => current >= previous ? current - previous : null;
}
