using System.Globalization;
using DBMonitor.Contracts;
using Microsoft.Data.Sqlite;

namespace DBMonitor.Portal;

public sealed class AlertEngine(PortalSettings settings)
{
    public List<AlertSignal> Evaluate(SampleBatch batch, SampleBatch? previous, IReadOnlyList<AlertRule> rules,string? onlyTarget=null)
    {
        var signals = new List<AlertSignal>();
        foreach (var expected in settings.ActiveTargets.Where(t=>onlyTarget is null||t.Id==onlyTarget))
        {
            var target = batch.Targets.FirstOrDefault(t => t.Id == expected.Id);
            var valid = target is not null && target.ObservedAt <= batch.CollectedAt.AddSeconds(30) && target.ObservedAt >= batch.CollectedAt.AddSeconds(-180);
            Add("connection", valid ? !target!.Connected : null, null, target?.Connected == true ? "数据库连接恢复。" : $"连接失败，错误号 {target?.ErrorNumber}。");
            if (expected.Kind != "instance") continue;
            var connected = valid && target!.Connected;
            var okQueries = target?.Queries.Count > 0;
            var failures = target?.Queries.Where(q => q.Status != "ok").Select(q => q.Name + ": " + q.Status).ToArray() ?? [];
            Add("query", connected && okQueries ? failures.Length > 0 : null, failures.Length, failures.Length > 0 ? string.Join("；", failures) : "监控查询均成功。");
            if(expected.DatabaseType=="mysql"){
                var usable=connected&&target!.DatabaseType=="mysql";
                var replication=target?.Queries.FirstOrDefault(q=>q.Name=="mysql_replication");
                var channels=usable?MySqlMetrics.Rows(target,"mysql_replication"):null;
                var detail=channels is null?"复制状态不可用。":channels.Count==0?"未配置副本通道；不据此断言实例是主库。":string.Join("；",channels.Select(r=>{
                    var lag=MySqlMetrics.ObservedLag(r);
                    var delay=lag is null?"未知":lag.Value.ToString(CultureInfo.InvariantCulture)+" 秒";
                    return $"通道 {MySqlMetrics.Text(r,"Channel_Name")??"默认"}：I/O={MySqlMetrics.Text(r,"Replica_IO_Running")}，SQL={MySqlMetrics.Text(r,"Replica_SQL_Running")}，延迟={delay}";
                }));
                foreach(var id in new[]{"mysql_replication","mysql_replication_lag"}){
                    var rule=rules.FirstOrDefault(r=>r.Id==id);if(rule is null)continue;
                    var bad=!usable?null:id=="mysql_replication_lag"
                        ?MySqlMetrics.ReplicationLagBad(target,rule.Threshold)
                        :MySqlMetrics.ReplicationThreadBad(target);
                    signals.Add(new(id,expected.Id,expected.Name,bad,null,detail,ObservedAt:replication?.ObservedAt));
                }
                continue;
            }
            Check("database", "databases", rows => rows.Where(r => Text(r, "state_desc") != "ONLINE").Select(r => Text(r, "name") + ": " + Text(r, "state_desc")));
            Check("ag_replica", "ag_replicas", rows => rows.Where(r => True(r, "is_local") && (Text(r, "synchronization_health_desc") != "HEALTHY" || Text(r, "connected_state_desc") != "CONNECTED")).Select(r => Text(r, "ag_name") + ": " + Text(r, "synchronization_health_desc") + "/" + Text(r, "connected_state_desc")));
            Check("ag_database", "ag_databases", rows => rows.Where(r => True(r, "is_local") && (True(r, "is_suspended") || Text(r, "synchronization_health_desc") != "HEALTHY")).Select(r => Text(r, "database_name") + ": " + Text(r, "synchronization_state_desc") + (True(r, "is_suspended") ? " / 已挂起" : "")));
            var blocking = Rows(target, "blocking");
            var waits = blocking?.Where(r => Number(r, "blocking_session_id") > 0).ToList();
            var maxWait = waits?.Select(r => Number(r, "wait_time") / 1000).Max() ?? 0;
            Add("blocking", connected && blocking is not null ? waits!.Count > 0 && maxWait >= rules.Single(r => r.Id == "blocking").Threshold : null, maxWait,
                waits?.Count > 0 ? $"{waits.Count} 个请求被阻塞，最长等待 {maxWait:F1} 秒。" : "当前采样未发现阻塞请求。");
            var latency = WriteLatency(target, previous?.Targets.FirstOrDefault(t => t.Id == expected.Id));
            Add("write_latency", connected && latency.Valid ? latency.Value.HasValue && latency.Value > rules.Single(r => r.Id == "write_latency").Threshold : null, latency.Value,
                latency.Valid ? latency.Value.HasValue ? $"区间文件平均写延迟 {latency.Value:F2} ms。" : "本区间没有文件写入，当前无写延迟异常。" : "缺少连续有效的文件 I/O 采样。");
            var prior = previous?.Targets.FirstOrDefault(t => t.Id == expected.Id);
            foreach(var direction in new[]{"read","write"})
            {
                var ruleId="file_"+direction+"_spike";
                var peak=PeakFileLatency(target,prior,direction,rules.Single(r=>r.Id==ruleId).Threshold);
                Add(ruleId,connected?peak.Bad:null,peak.Value,peak.Detail);
            }
            var ioWaits=Rows(target,"io_waits");
            var longestIo=ioWaits?.OrderByDescending(r=>Number(r,"wait_time")).FirstOrDefault();
            var ioSeconds=longestIo is null?0:Number(longestIo,"wait_time")/1000;
            Add("io_wait",connected&&ioWaits is not null?ioSeconds>=rules.Single(r=>r.Id=="io_wait").Threshold&&ioWaits.Count>0:null,ioSeconds,
                longestIo is null?"本次采样未观察到应用 I/O / 日志等待。":$"会话 {Text(longestIo,"session_id")}，数据库 {Text(longestIo,"database_id")}，等待 {Text(longestIo,"wait_type")} 已达 {ioSeconds:F1} 秒；可能影响写入响应，不代表已确认磁盘故障或应用超时。");
            var applicationRequests=ApplicationRequests(target);
            var longestRequest=applicationRequests?.OrderByDescending(r=>Number(r,"total_elapsed_time")).FirstOrDefault();
            var requestSeconds=longestRequest is null?0:Number(longestRequest,"total_elapsed_time")/1000;
            Add("request_duration",connected&&applicationRequests is not null?requestSeconds>=rules.Single(r=>r.Id=="request_duration").Threshold&&applicationRequests.Count>0:null,requestSeconds,
                longestRequest is null?"本次采样未观察到正在执行的用户请求。":$"会话 {Text(longestRequest,"session_id")}，数据库 {Text(longestRequest,"database_id")}，当前请求已运行 {requestSeconds:F1} 秒；这是执行时长预警，不等于请求已失败。");
            var read = FileLatency(target, prior, "read");
            Add("read_latency", connected && read.Valid ? read.Value.HasValue && read.Value > rules.Single(r => r.Id == "read_latency").Threshold : null, read.Value,
                read.Valid ? read.Value.HasValue ? $"区间文件平均读延迟 {read.Value:F2} ms。" : "本区间没有文件读取。" : "缺少连续有效的文件 I/O 采样。");
            var deadlocks = Deadlocks(target, prior);
            Add("deadlock", connected && deadlocks.HasValue ? deadlocks >= rules.Single(r => r.Id == "deadlock").Threshold : null, deadlocks,
                deadlocks.HasValue ? $"实例本采样区间发生 {deadlocks:F0} 次死锁；累计计数差值，包含采样间隙内已结束的死锁。" : "死锁计数缺失、重置或采样间隔无效。");
            var pending = Rows(target, "io_pending")?.FirstOrDefault();
            foreach(var ruleId in new[]{"disk_space","disk_critical"})
            {
                var capacity=VolumeCapacity.Evaluate(target,rules.Single(r=>r.Id==ruleId).Threshold);
                Add(ruleId,connected?capacity.Bad:null,capacity.Value,capacity.Detail);
            }
            var oldest = pending is null ? null : Number(pending, "oldest_pending_ms");
            Add("long_io", connected && oldest.HasValue ? oldest >= rules.Single(r => r.Id == "long_io").Threshold : null, oldest,
                oldest.HasValue ? $"当前最长未完成 I/O {oldest:F0} ms；这是未完成请求时长，不代表已确认磁盘超时。" : "未取得待完成 I/O 采样。");
            void Check(string rule, string query, Func<IReadOnlyList<Dictionary<string, object?>>, IEnumerable<string>> select)
            {
                var rows = Rows(target, query); var errors = rows is null ? [] : select(rows).ToArray();
                Add(rule, connected && rows is not null ? errors.Length > 0 : null, errors.Length, errors.Length > 0 ? string.Join("；", errors).Truncate(1500) : "当前有效采样未发现异常。");
            }
            void Add(string rule, bool? bad, double? value, string detail)
            {
                var query=rule switch{"database"=>"databases","disk_space" or "disk_critical"=>"volume_capacity",_=>null};
                var time=bad is not null&&query is not null?target?.Queries.FirstOrDefault(q=>q.Name==query)?.ObservedAt:null;
                // Repeated cached failures must not count as several SQL query failures.
                if(rule=="query"&&bad==true)time=target?.Queries.Where(q=>q.Status!="ok").Select(q=>q.ObservedAt??target.ObservedAt).Max();
                signals.Add(new(rule,expected.Id,expected.Name,bad,value,detail,
                    bad==true?EvidenceFactory.For(rule,target,previous?.Targets.FirstOrDefault(t=>t.Id==expected.Id)):null,time,rule=="deadlock"&&bad==true?DeadlockWindow.Create(target,previous?.Targets.FirstOrDefault(t=>t.Id==expected.Id)):null));
            }
        }
        return signals;
    }
    public List<AlertSignal> Freshness(SampleBatch? batch, DateTimeOffset now, double threshold)
    {
        return settings.ActiveTargets.Select(expected =>
        {
            var target = batch?.Targets.FirstOrDefault(t => t.Id == expected.Id);
            var seconds = target is null ? (double?)null : (now - target.ObservedAt).TotalSeconds;
            return new AlertSignal("stale", expected.Id, expected.Name, seconds is null || seconds > threshold || seconds < -30, seconds,
                seconds is null ? "尚未收到目标采样。" : seconds < -30 ? "采样时钟超前，数据状态无法确定。" : seconds > threshold ? $"距上次采样 {seconds:F0} 秒，超过 {threshold:F0} 秒阈值。" : "已收到新鲜的目标采样。");
        }).ToList();
    }
    internal static IReadOnlyList<Dictionary<string, object?>>? Rows(TargetSnapshot? t, string name) => t?.Queries.FirstOrDefault(q => q.Name == name && SamplingIntervals.Usable(t,q))?.Rows;
    internal static IReadOnlyList<Dictionary<string,object?>>? ApplicationRequests(TargetSnapshot? target)=>Rows(target,"blocking")?.Where(row=>
        !string.Equals(Text(row,"wait_type"),"SP_SERVER_DIAGNOSTICS_SLEEP",StringComparison.OrdinalIgnoreCase)&&
        !(Text(row,"command")??"").StartsWith("BACKUP",StringComparison.OrdinalIgnoreCase)&&
        !(Text(row,"command")??"").StartsWith("RESTORE",StringComparison.OrdinalIgnoreCase)).ToList();
    internal static string? Text(Dictionary<string, object?> row, string key) => row.TryGetValue(key, out var value) ? value?.ToString()?.Trim() : null;
    internal static bool True(Dictionary<string, object?> row, string key) => string.Equals(Text(row, key), "true", StringComparison.OrdinalIgnoreCase) || Text(row, key) == "1";
    internal static double? Number(Dictionary<string, object?> row, string key) => double.TryParse(Text(row, key), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) ? value : null;
    public static (bool Valid, double? Value) WriteLatency(TargetSnapshot? target, TargetSnapshot? previous)
        => FileLatency(target, previous, "write");
    public static double? Deadlocks(TargetSnapshot? target, TargetSnapshot? previous)
    {
        if (!ValidInterval(target, previous)) return null;
        double? Count(TargetSnapshot t)
        {
            var row = Rows(t, "performance_counters")?.SingleOrDefault(r => Text(r, "counter_name") == "Number of Deadlocks/sec" && Text(r, "instance_name") == "_Total");
            return row is not null && Number(row, "cntr_type") is 272696576 or 272696320 ? Number(row, "cntr_value") : null;
        }
        var current = Count(target!); var prior = Count(previous!);
        return current >= prior ? current - prior : null;
    }
    internal static bool ValidInterval(TargetSnapshot? target, TargetSnapshot? previous)
    {
        if (target?.Connected != true || previous?.Connected != true || target.SourceCollectorId!=previous.SourceCollectorId || target.Endpoint!=previous.Endpoint || (target.ObservedAt - previous.ObservedAt).TotalSeconds is < 10 or > 180) return false;
        string? Boot(TargetSnapshot t) => Rows(t, "instances")?.Select(r => Text(r, "sqlserver_start_time")).FirstOrDefault(x => x is not null);
        var identity=Rows(target,"identity")?.FirstOrDefault();var oldIdentity=Rows(previous,"identity")?.FirstOrDefault();
        if(identity is not null&&oldIdentity is not null&&(Text(identity,"server_name")!=Text(oldIdentity,"server_name")||Text(identity,"physical_host")!=Text(oldIdentity,"physical_host")))return false;
        return Boot(target) is string boot && boot == Boot(previous);
    }
    public static (bool Valid, double? Value) FileLatency(TargetSnapshot? target, TargetSnapshot? previous, string direction)
    {
        if (direction is not ("read" or "write")) throw new ArgumentException("Invalid I/O direction.");
        if (!ValidInterval(target, previous)) return (false, null);
        var current = Rows(target, "file_io_counters"); var prior = Rows(previous, "file_io_counters");
        string Key(Dictionary<string, object?> r) => Text(r, "database_id") + "/" + Text(r, "file_id");
        if (current is null || prior is null || current.Count == 0 || !current.Select(Key).ToHashSet().SetEquals(prior.Select(Key))) return (false, null);
        double operations = 0, stalls = 0;
        foreach (var row in current)
        {
            var old = prior.First(r => Key(r) == Key(row));
            var writes = Number(row, $"num_of_{direction}s") - Number(old, $"num_of_{direction}s"); var wait = Number(row, $"io_stall_{direction}_ms") - Number(old, $"io_stall_{direction}_ms");
            if (writes is null || wait is null || writes < 0 || wait < 0) return (false, null); operations += writes.Value; stalls += wait.Value;
        }
        return (true, operations > 0 ? stalls / operations : null);
    }
    public static (bool? Bad,double? Value,string Detail) PeakFileLatency(TargetSnapshot? target,TargetSnapshot? previous,string direction,double threshold)
    {
        if(direction is not ("read" or "write"))throw new ArgumentException("Invalid I/O direction.");
        const string unknown="缺少同一实例、同一来源的连续文件 I/O 计数，无法判断单文件延迟。";
        if(!ValidInterval(target,previous))return(null,null,unknown);
        var current=Rows(target,"file_io_counters");var prior=Rows(previous,"file_io_counters");
        if(current is null||prior is null||current.Count==0)return(null,null,unknown);
        string Key(Dictionary<string,object?> row)=>Text(row,"database_id")+"/"+Text(row,"file_id");
        var complete=current.Select(Key).ToHashSet().SetEquals(prior.Select(Key));
        double? peak=null;Dictionary<string,object?>? selected=null;
        foreach(var row in current)
        {
            var matches=prior.Where(r=>Key(r)==Key(row)).ToArray();
            if(matches.Length!=1){complete=false;continue;}
            var operations=Number(row,$"num_of_{direction}s")-Number(matches[0],$"num_of_{direction}s");
            var stalls=Number(row,$"io_stall_{direction}_ms")-Number(matches[0],$"io_stall_{direction}_ms");
            if(operations is null or <0||stalls is null or <0){complete=false;continue;}
            if(operations==0)continue;
            var latency=stalls/operations;
            if(peak is null||latency>peak){peak=latency;selected=row;}
        }
        var bad=peak>=threshold?true:complete?false:(bool?)null;
        return(bad,peak,selected is null?(complete?"本有效区间无对应文件读写操作。":unknown):
            $"数据库 {Text(selected,"database_name")??Text(selected,"database_id")}，文件 ID {Text(selected,"file_id")}，本区间平均{(direction=="write"?"写":"读")}延迟 {peak:F2} ms，阈值 ≥ {threshold:F1} ms；单文件观测，不是单次 I/O 峰值。"+(complete?"":" 部分文件基线缺失。"));
    }
}
public static class AlertStrings { public static string Truncate(this string text, int max) => text.Length > max ? text[..max] : text; }

public sealed record AlertCursor(string Time, string BatchId);
public sealed class AlertSource(PortalSettings settings)
{
    public async IAsyncEnumerable<SampleBatch> After(AlertCursor? cursor, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancel)
    {
        await using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = settings.DatabasePath, Mode = SqliteOpenMode.ReadOnly, DefaultTimeout = 5 }.ToString());
        await db.OpenAsync(cancel); using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT payload FROM batches WHERE collector_id=$collector AND mode='live' AND (collected_at>$time OR (collected_at=$time AND batch_id>$batch)) ORDER BY collected_at,batch_id LIMIT 300";
        cmd.Parameters.AddWithValue("$collector", settings.CollectorId); cmd.Parameters.AddWithValue("$time", cursor?.Time ?? AlertJson.Time(DateTimeOffset.UtcNow.AddDays(-7))); cmd.Parameters.AddWithValue("$batch", cursor?.BatchId ?? "");
        await using var reader = await cmd.ExecuteReaderAsync(cancel);
        while (await reader.ReadAsync(cancel))
        {
            cancel.ThrowIfCancellationRequested();
            yield return AlertJson.Read<SampleBatch>(reader.GetString(0));
        }
    }
}
public sealed class AlertWorker(AlertStore store, AlertSource source, AlertEngine engine, ILogger<AlertWorker> logger,PortalSettings settings) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var initialReplay = store.Meta("cursor") is null;
        var previous = store.Meta("previous_batch") is string saved ? AlertJson.Read<SampleBatch>(saved) : null;
        var started = DateTimeOffset.UtcNow; var cleanup = DateTimeOffset.MinValue;var freshnessResumeAfter=DateTimeOffset.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var license=settings.LicenseStatus();
                if(!license.Allowed){store.SetMeta("engine_pause_reason",license.Reason);store.SetMeta("engine_error","");store.SetMeta("engine_tick",AlertJson.Time(DateTimeOffset.UtcNow));await Task.Delay(TimeSpan.FromSeconds(15),stoppingToken);continue;}
                if(!string.IsNullOrEmpty(store.Meta("engine_pause_reason"))){freshnessResumeAfter=DateTimeOffset.UtcNow.AddSeconds(180);previous=null;store.SetMeta("engine_pause_reason","");}
                var cursor = store.Meta("cursor") is string text ? AlertJson.Read<AlertCursor>(text) : null;
                var count = 0; var rules = store.Rules();
                await foreach (var batch in source.After(cursor, stoppingToken))
                {
                    count++;
                    var now = DateTimeOffset.UtcNow;
                    var historical = initialReplay || batch.CollectedAt < now.AddSeconds(-180) || batch.CollectedAt > now.AddSeconds(30);
                    if (store.Meta("coverage_start") is null) store.SetMeta("coverage_start", AlertJson.Time(batch.CollectedAt));
                    var threshold = rules.Single(r => r.Id == "stale").Threshold;
                    if (previous is not null && (batch.CollectedAt - previous.CollectedAt).TotalSeconds > threshold + 1)
                    {
                        var gapTime = previous.CollectedAt.AddSeconds(threshold + 1);
                        store.Apply(engine.Freshness(previous, gapTime, threshold), gapTime, false);
                    }
                    if (historical) store.Apply(engine.Freshness(batch, batch.CollectedAt, threshold), batch.CollectedAt, false);
                    store.Apply(engine.Evaluate(batch, previous, rules), batch.CollectedAt, !historical,
                        AlertJson.Write(new AlertCursor(AlertJson.Time(batch.CollectedAt), batch.BatchId.ToString())), AlertJson.Write(batch),batch);
                    previous = batch;
                }
                if (count == 300) continue;
                initialReplay = false;
                if (DateTimeOffset.UtcNow>=freshnessResumeAfter&&(previous is not null || DateTimeOffset.UtcNow - started > TimeSpan.FromSeconds(180)))
                    store.Apply(engine.Freshness(previous, DateTimeOffset.UtcNow, rules.Single(r => r.Id == "stale").Threshold), DateTimeOffset.UtcNow, true);
                store.SetMeta("engine_error", "");
                store.SetMeta("engine_tick", AlertJson.Time(DateTimeOffset.UtcNow));
                if (DateTimeOffset.UtcNow - cleanup > TimeSpan.FromHours(1)) { store.Cleanup(DateTimeOffset.UtcNow); cleanup = DateTimeOffset.UtcNow; }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception) { store.SetMeta("engine_error", "告警检测暂时失败：" + exception.GetType().Name); logger.LogWarning("Alert evaluation failed: {Type}", exception.GetType().Name); }
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        }
    }
}
