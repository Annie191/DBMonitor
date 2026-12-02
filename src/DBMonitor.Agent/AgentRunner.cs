using System.Text.Json;
using System.Net.Http.Json;
using DBMonitor.Contracts;

namespace DBMonitor.Agent;

public sealed class AgentRunner(AgentOptions options, HttpClient http, IDatabaseCollector collector, ILogger<AgentRunner> logger, DiagnosticLog log, EnrollmentClient enrollment)
{
    private volatile AgentAssignment? assignment;
    bool configurationConfirmed;
    public List<SqlTarget> DatabaseLogTargets(){var current=assignment;return options.ManagedConfiguration&&current is {Enabled:true,DatabaseLogVersion:1}&&current.License?.Allowed!=false&&!(current.License?.ValidUntil is {} until&&DateTimeOffset.UtcNow>=until)?current.Targets.Where(t=>t.Kind=="instance"&&t.DatabaseType=="sqlserver").ToList():[];}
    public SamplingIntervals Sampling => SamplingIntervals.FromLegacyInterval(assignment?.IntervalSeconds??options.IntervalSeconds);
    public bool Layered => !options.ManagedConfiguration||assignment?.SamplingVersion==1;
    public int IntervalSeconds => Layered?Sampling.PerformanceSeconds:assignment?.IntervalSeconds??options.IntervalSeconds;
    DateTimeOffset lastConfiguration=DateTimeOffset.MinValue,lastHealth=DateTimeOffset.MinValue,lastSuccessLog=DateTimeOffset.MinValue;
    async Task SyncConfiguration(CancellationToken cancellation)
    {
        if(!options.ManagedConfiguration)return;
        if(DateTimeOffset.UtcNow-lastConfiguration<TimeSpan.FromSeconds(60)&&assignment is not null)return;
        lastConfiguration=DateTimeOffset.UtcNow;
        using var fetchBudget=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        fetchBudget.CancelAfter(TimeSpan.FromSeconds(3));
        var path=Path.Combine(options.DataDirectory,"assignment.json");
        void Validate(AgentAssignment a){if(a is null||a.Revision<0||a.SamplingVersion is <0 or >1||a.DatabaseLogVersion is <0 or >1||a.IntervalSeconds is <15 or >120||a.Targets is null||a.Targets.Count>20||a.Targets.Any(t=>t is null)||a.Targets.Select(t=>t.Id).Distinct().Count()!=a.Targets.Count)throw new ArgumentException("Invalid assignment.");foreach(var t in a.Targets)t.Validate();}
        if(assignment is null&&File.Exists(path))try{var cached=JsonSerializer.Deserialize<AgentAssignment>(await File.ReadAllTextAsync(path,cancellation),Wire.Json)!;Validate(cached);assignment=cached;log.Emit("config_cache_loaded",fields:[("revision",cached.Revision)]);}catch(Exception e) when(e is JsonException or ArgumentException or IOException){log.Emit("config_cache_invalid","error",fields:[("errorType",e.GetType().Name)]);}
        configurationConfirmed=false;
        try
        {
            using var response=await http.GetAsync(options.ReceiverUrl.TrimEnd('/')+"/api/v1/agent/config",fetchBudget.Token);
            if(!response.IsSuccessStatusCode){log.Emit("config_fetch_failed","warning",fields:[("httpStatus",(int)response.StatusCode)]);return;}
            await response.Content.LoadIntoBufferAsync(32768,fetchBudget.Token);
            var next=JsonSerializer.Deserialize<AgentAssignment>(await response.Content.ReadAsStringAsync(fetchBudget.Token),Wire.Json)!;Validate(next);
            var current=assignment;
            // Keep value comparison for all response changes, in addition to
            // server revision updates that invalidate legacy Agent caches.
            var changed=current is null
                ||current.Revision!=next.Revision
                ||current.Enabled!=next.Enabled
                ||current.IntervalSeconds!=next.IntervalSeconds
                ||current.License!=next.License
                ||current.SamplingVersion!=next.SamplingVersion
                ||current.DatabaseLogVersion!=next.DatabaseLogVersion
                ||!current.Targets.SequenceEqual(next.Targets);
            if(changed){
                await File.WriteAllTextAsync(path+".tmp",JsonSerializer.Serialize(next,Wire.Json),cancellation);
                File.Move(path+".tmp",path,true);
                assignment=next;
                log.Emit("config_applied",fields:[("revision",next.Revision),("count",next.Targets.Count),("mode",Layered?"layered":"legacy_complete")]);
            }
            configurationConfirmed=true;
        }
        catch(Exception e) when(!cancellation.IsCancellationRequested){log.Emit("config_fetch_failed","warning",fields:[("errorType",e.GetType().Name)]);}
    }
    async Task SendHealth(CancellationToken cancellation)
    {
        if(!options.ManagedConfiguration)return;
        if(DateTimeOffset.UtcNow-lastHealth<TimeSpan.FromSeconds(60))return;
        lastHealth=DateTimeOffset.UtcNow;
        using var healthBudget=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        healthBudget.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            using var heartbeat=await http.PostAsJsonAsync(options.ReceiverUrl.TrimEnd('/')+"/api/v1/agent/heartbeat",new AgentHeartbeat(Environment.MachineName,AgentVersion.Current,assignment?.Revision??0,Directory.GetFiles(Spool,"*.json").Length,Layered?Sampling:null),Wire.Json,healthBudget.Token);
            if(!heartbeat.IsSuccessStatusCode)log.Emit("heartbeat_failed","warning",fields:[("httpStatus",(int)heartbeat.StatusCode)]);
            var pending=log.Pending();if(pending.Length==0)return;
            using var response=await http.PostAsJsonAsync(options.ReceiverUrl.TrimEnd('/')+"/api/v1/agent/diagnostics",pending.Select(p=>p.Event).ToArray(),Wire.Json,healthBudget.Token);
            if(response.IsSuccessStatusCode){await response.Content.LoadIntoBufferAsync(8192,healthBudget.Token);var ids=await response.Content.ReadFromJsonAsync<List<Guid>>(Wire.Json,healthBudget.Token);if(ids is not null)log.Acknowledge(pending.Where(p=>ids.Contains(p.Event.Id)));}
        }
        catch(Exception e) when(!cancellation.IsCancellationRequested){log.Emit("health_upload_failed","warning",fields:[("errorType",e.GetType().Name)]);}
    }
    private string Spool => Path.Combine(options.DataDirectory, "spool");
    public async Task<bool> RunOnce(bool selfTest, CancellationToken cancellation, bool replayOnly = false)
    {
        Directory.CreateDirectory(Spool);
        // A manual --once invocation must not race the service over the same queue.
        using var spoolLock = new FileStream(Path.Combine(options.DataDirectory, ".cycle.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if(!await enrollment.Ready(cancellation))return false;
        await SyncConfiguration(cancellation);
        if(replayOnly&&(!options.ManagedConfiguration||!configurationConfirmed||assignment is null||assignment.Targets.Any(t=>t.DatabaseType!="sqlserver")))
        {
            log.Emit("rollback_prepare_refused","warning",fields:[("reason","fresh_sqlserver_assignment_required")]);
            await SendHealth(cancellation);return false;
        }
        if(assignment?.License is { } license&&(!license.Allowed||license.ValidUntil is { } until&&DateTimeOffset.UtcNow>=until)){
            if(!replayOnly)foreach(var file in new DirectoryInfo(Spool).GetFiles("*.json").Where(f=>f.LastWriteTimeUtc<DateTime.UtcNow.AddHours(-24))){file.Delete();log.Emit("spool_expired","warning");}
            log.Emit("license_paused","warning",fields:[("state",license.State)]);await SendHealth(cancellation);return !replayOnly;
        }
        if(options.ManagedConfiguration&&(assignment is null||!assignment.Enabled)){await SendHealth(cancellation);return !replayOnly;}
        var createCurrent = !replayOnly && (!options.ManagedConfiguration || assignment!.Targets.Count > 0);
        var snapshots = new List<TargetSnapshot>();
        if (createCurrent && !selfTest)
        {
            var targets=assignment?.Targets??options.Targets;
            collector.RetainTargets(targets);
            using var slots=new SemaphoreSlim(2);
            var collected=await Task.WhenAll(targets.Select(async target=>{
                await slots.WaitAsync(cancellation);
                try{return await collector.Collect(target,cancellation,Sampling,Layered);}
                finally{slots.Release();}
            }));
            snapshots.AddRange(collected);
        }
        SampleBatch? batch = null;
        string? currentPath = null;
        if (createCurrent)
        {
            batch = new SampleBatch(1, Guid.NewGuid(), options.CollectorId, selfTest ? "self-test" : "live", DateTimeOffset.UtcNow, snapshots);
            foreach(var t in snapshots){if(!t.Connected)log.Emit("sql_connect_failed","error",t.Id,batch.BatchId.ToString(),("errorNumber",t.ErrorNumber));foreach(var q in t.Queries.Where(q=>q.Status!="ok"))log.Emit("sql_query_failed","error",t.Id,batch.BatchId.ToString(),("query",q.Name),("errorNumber",q.ErrorNumber));}
            batch=BackupPayload.Fit(batch);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(batch, Wire.Json);
            if (bytes.Length > Wire.MaxBatchBytes) { log.Emit("batch_too_large","error",batch:batch.BatchId.ToString());await SendHealth(cancellation);logger.LogError("Batch exceeds limit; sampling gap recorded. Reduce target count per agent."); return false; }
            var files = new DirectoryInfo(Spool).GetFiles("*.json").OrderBy(file => file.Name, StringComparer.Ordinal).ToList();
            foreach (var file in files.Where(file => file.LastWriteTimeUtc < DateTime.UtcNow.AddHours(-24)).ToArray())
            {
                file.Delete(); files.Remove(file); log.Emit("spool_expired","warning");logger.LogWarning("Expired unsent batch removed; sampling gap.");
            }
            long stored = files.Sum(file => file.Length);
            while (stored + bytes.Length > options.MaxSpoolMiB * 1024L * 1024L && files.Count > 0)
            {
                var oldest = files[0]; stored -= oldest.Length; oldest.Delete(); files.RemoveAt(0);log.Emit("spool_capacity_exceeded","warning"); logger.LogWarning("Spool full; oldest unsent batch removed; sampling gap.");
            }
            var path = Path.Combine(Spool, $"{DateTime.UtcNow:yyyyMMddHHmmssfffffff}-{batch.BatchId}.json");
            var temp = path + ".tmp";
            await File.WriteAllBytesAsync(temp, bytes, cancellation); File.Move(temp, path);
            currentPath = Path.GetFullPath(path);
        }
        var deliveredCurrent = false;
        // Restore live visibility immediately after an outage; use the remaining
        // bounded slots to replay the oldest history with its original batch IDs.
        var pathComparer=OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal;
        using var uploadBudget=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        uploadBudget.CancelAfter(TimeSpan.FromSeconds(5));
        foreach (var file in new DirectoryInfo(Spool).GetFiles("*.json")
            .OrderByDescending(file=>currentPath is not null&&pathComparer.Equals(file.FullName,currentPath))
            .ThenBy(file => file.Name, StringComparer.Ordinal).Take(10))
        {
            try
            {
                var pending = await File.ReadAllBytesAsync(file.FullName, cancellation);
                var expectedBatch = JsonSerializer.Deserialize<SampleBatch>(pending, Wire.Json)!;
                // A filtered Assignment cannot distinguish capability loss from
                // removed bindings. Submit the original immutable batch so the
                // Receiver can retain eligible targets and acknowledge its ID.
                using var content = new ByteArrayContent(pending);
                content.Headers.ContentType = new("application/json");
                using var request = new HttpRequestMessage(HttpMethod.Post, options.ReceiverUrl.TrimEnd('/') + "/api/v1/batches") { Content = content };
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, uploadBudget.Token);
                if (!response.IsSuccessStatusCode) { log.Emit("batch_rejected","warning",batch:expectedBatch.BatchId.ToString(),fields:[("httpStatus",(int)response.StatusCode)]);logger.LogWarning("Receiver rejected batch (HTTP {Code}); retained for retry.", (int)response.StatusCode); break; }
                await response.Content.LoadIntoBufferAsync(4096, uploadBudget.Token);
                var ack = JsonSerializer.Deserialize<BatchAcknowledgment>(await response.Content.ReadAsStringAsync(uploadBudget.Token), Wire.Json);
                if (ack is null || !ack.Acknowledged || ack.BatchId != expectedBatch.BatchId || ack.Mode != expectedBatch.Mode)
                { log.Emit("ack_invalid","error",batch:expectedBatch.BatchId.ToString());logger.LogWarning("Receiver acknowledgment did not match batch; retained for retry."); break; }
                // Receiver responds only after durable commit, including duplicate ACKs.
                file.Delete(); if (pathComparer.Equals(file.FullName,currentPath)) deliveredCurrent = true;
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !cancellation.IsCancellationRequested)
            { log.Emit("receiver_unavailable","warning",fields:[("errorType",exception.GetType().Name)]);logger.LogWarning("Receiver unavailable; batch retained for retry."); break; }
            catch (JsonException) { logger.LogWarning("Invalid batch or acknowledgment JSON; retained for inspection/retry."); break; }
        }
        var delivered = currentPath is null ? !Directory.EnumerateFiles(Spool,"*.json").Any() : deliveredCurrent;
        if(!delivered||DateTimeOffset.UtcNow-lastSuccessLog>=TimeSpan.FromSeconds(60))
        {
            logger.LogInformation("Cycle completed. Mode={Mode}; targets={Count}; batchDelivered={Delivered}; queued={Queued}", batch?.Mode??"replay", snapshots.Count, delivered, Directory.GetFiles(Spool, "*.json").Length);
            log.Emit(delivered?"batch_delivered":"batch_queued",delivered?"info":"warning",batch:batch?.BatchId.ToString()??"",fields:[("count",snapshots.Count),("queued",Directory.GetFiles(Spool,"*.json").Length)]);
            if(delivered)lastSuccessLog=DateTimeOffset.UtcNow;
        }
        await SendHealth(cancellation);
        return delivered;
    }
}
public sealed class Worker(AgentRunner runner, DiagnosticLog log, ILogger<Worker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            var cycle=System.Diagnostics.Stopwatch.StartNew();
            try { await runner.RunOnce(false, cancellation); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { break; }
            catch (Exception exception) { log.Emit("cycle_failed","error",fields:[("errorType",exception.GetType().Name)]);logger.LogError("Collection cycle failed ({ErrorType}); will retry.", exception.GetType().Name); }
            if(cycle.Elapsed.TotalSeconds>runner.IntervalSeconds)log.Emit("collection_overrun","warning",fields:[("durationMs",cycle.Elapsed.TotalMilliseconds)]);
            try { await Task.Delay(NextDelay(runner.IntervalSeconds,cycle.Elapsed), cancellation); }
            catch (OperationCanceledException) { break; }
        }
    }
    public static TimeSpan NextDelay(int intervalSeconds,TimeSpan elapsed)=>TimeSpan.FromMilliseconds(Math.Max(1000,intervalSeconds*1000-elapsed.TotalMilliseconds));
}
