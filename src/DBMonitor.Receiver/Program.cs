using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DBMonitor.Contracts;
using DBMonitor.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.AspNetCore.RateLimiting;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http.Features;
using DBMonitor.Licensing;

var settingsFile = Environment.GetEnvironmentVariable("DBMONITOR_RECEIVER_CONFIG") ?? "receiver.json";
var settings = JsonSerializer.Deserialize<ReceiverSettings>(File.ReadAllText(settingsFile), Wire.Json) ?? throw new ArgumentException("Missing receiver settings.");
if (!Path.IsPathFullyQualified(settings.DatabasePath) || !Path.IsPathFullyQualified(settings.ReadTokenFile) || settings.Collectors is null || settings.Collectors.Count == 0 && settings.ControlDatabasePath is null || settings.Collectors.Any(c => c is null || string.IsNullOrWhiteSpace(c.Id) || !Path.IsPathFullyQualified(c.TokenFile) || c.TargetIds is null || c.TargetIds.Count == 0 || c.TargetIds.Any(string.IsNullOrWhiteSpace)) || settings.Collectors.Select(c => c.Id).Distinct().Count() != settings.Collectors.Count) throw new ArgumentException("Invalid receiver settings.");
Directory.CreateDirectory(Path.GetDirectoryName(settings.DatabasePath)!);
var readerToken = File.ReadAllText(settings.ReadTokenFile).Trim();
var collectorTokens = settings.Collectors.ToDictionary(c => c.Id, c => File.ReadAllText(c.TokenFile).Trim());
if (readerToken.Length < 32 || readerToken.Any(char.IsWhiteSpace) || collectorTokens.Values.Any(token => token.Length < 32 || token.Any(char.IsWhiteSpace)) || collectorTokens.Values.Append(readerToken).Distinct().Count() != collectorTokens.Count + 1) throw new ArgumentException("Tokens must be unique, without whitespace, and contain at least 32 characters.");
var connectionString = new SqliteConnectionStringBuilder { DataSource = settings.DatabasePath, Mode = SqliteOpenMode.ReadWriteCreate }.ToString();
await using (var db = new SqliteConnection(connectionString))
{
    await db.OpenAsync();
    var command = db.CreateCommand();
    command.CommandText = "PRAGMA journal_mode=WAL; CREATE TABLE IF NOT EXISTS batches(collector_id TEXT NOT NULL,batch_id TEXT NOT NULL,mode TEXT NOT NULL,collected_at TEXT NOT NULL,received_at TEXT NOT NULL,payload TEXT NOT NULL,PRIMARY KEY(collector_id,batch_id)); CREATE INDEX IF NOT EXISTS ix_batches_time ON batches(collected_at);";
    await command.ExecuteNonQueryAsync();
}
var databaseEvents=new DatabaseEventStore(settings.ControlDatabasePath??settings.DatabasePath);
var control=settings.ControlDatabasePath is null?null:new ControlStore(settings.ControlDatabasePath);
var licensing=new LicenseStore(settings.ControlDatabasePath??Path.Combine(Path.GetDirectoryName(settings.DatabasePath)!,"license.db"));
if(control is not null)control.Licensing=licensing;
var log=new DiagnosticLog(Path.Combine(Path.GetDirectoryName(settings.DatabasePath)!,"logs"),"receiver",central:control is null?null:e=>control.AddDiagnostics([e]));
var canonical=control is null?null:new CanonicalStore(settings.DatabasePath,control,log);
canonical?.Initialize(settings.Collectors.FirstOrDefault(c=>control!.Read().Collectors.Any(r=>r.Id==c.Id))?.Id??settings.Collectors.FirstOrDefault()?.Id);
if(args.Contains("--initialize-storage")){Console.WriteLine("Receiver storage initialized. No collectors or targets have been auto-approved.");return;}
var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = Wire.MaxBatchBytes);
builder.Services.AddRateLimiter(options=>{
    options.RejectionStatusCode=429;
    options.AddPolicy("enrollment",ctx=>RateLimitPartition.GetFixedWindowLimiter(ctx.Connection.RemoteIpAddress?.ToString()??"unknown",_=>new FixedWindowRateLimiterOptions{PermitLimit=120,Window=TimeSpan.FromMinutes(1),QueueLimit=0}));
});
var app = builder.Build();
app.Use(async(ctx,next)=>{try{await next();}catch(Exception e){log.Emit("request_failed","error",fields:[("errorType",e.GetType().Name)]);if(!ctx.Response.HasStarted){ctx.Response.StatusCode=500;await ctx.Response.WriteAsJsonAsync(new{error="receiver_error"});}}});
app.UseRateLimiter();
if(control is not null)
{
    app.MapPost("/api/v1/enrollments",async(HttpContext ctx)=>{
        ctx.Response.Headers.CacheControl="no-store";
        var limit=ctx.Features.Get<IHttpMaxRequestBodySizeFeature>();if(limit is not null&&!limit.IsReadOnly)limit.MaxRequestBodySize=8192;
        if(ctx.Request.ContentLength>8192)return Results.StatusCode(413);
        try{
            var request=await ctx.Request.ReadFromJsonAsync<EnrollmentRequest>();if(request is null)return Results.BadRequest();
            var status=control.RegisterEnrollment(ctx.Request.Headers.Authorization.ToString(),request,ctx.Connection.RemoteIpAddress?.ToString()??"unknown");
            if(status?.Status is "pending" or "approved")control.RecordEngineCapabilities(request.CollectorId,ctx.Request.Headers["X-DBMonitor-Engines"].ToString());
            return status is null?Results.Unauthorized():Results.Json(status);
        }catch(BadHttpRequestException e){return Results.StatusCode(e.StatusCode);}catch(Exception e) when(e is JsonException or ArgumentException){return Results.BadRequest(new{error="invalid_enrollment"});}
    }).RequireRateLimiting("enrollment");
    app.MapGet("/api/v1/enrollments/{id}",(string id,HttpContext ctx)=>{
        ctx.Response.Headers.CacheControl="no-store";
        var status=control.GetEnrollmentStatus(id,ctx.Request.Headers.Authorization.ToString());
        if(status is null)return Results.NotFound();
        try{if(status.Status is "pending" or "approved")control.RecordEngineCapabilities(id,ctx.Request.Headers["X-DBMonitor-Engines"].ToString());}
        catch(ArgumentException){return Results.BadRequest(new{error="invalid_engine_capabilities"});}
        return Results.Json(status);
    }).RequireRateLimiting("enrollment");
    app.MapGet("/api/v1/agent/config",(HttpRequest request)=>{
        var c=control.Authenticate(request.Headers.Authorization.ToString());if(c is null)return Results.Unauthorized();
        try{
            var capability=control.RecordEngineCapabilities(c.Id,request.Headers["X-DBMonitor-Engines"].ToString());
            return Results.Json(control.Assignment(c.Id,capability.Engines));
        }catch(ArgumentException){return Results.BadRequest(new{error="invalid_engine_capabilities"});}
    });
    app.MapPost("/api/v1/agent/database-events",async(HttpContext ctx)=>{
        var sender=control.Authenticate(ctx.Request.Headers.Authorization.ToString());
        if(sender is null)return Results.Unauthorized();
        var size=ctx.Features.Get<IHttpMaxRequestBodySizeFeature>();if(size is not null&&!size.IsReadOnly)size.MaxRequestBodySize=DatabaseEventPolicy.MaxBytes;
        try{
            var batch=await ctx.Request.ReadFromJsonAsync<DatabaseEventBatch>(Wire.Json,ctx.RequestAborted);
            if(batch is null||!DatabaseEventPolicy.Valid(batch,DateTimeOffset.UtcNow))return Results.BadRequest(new{error="invalid_database_events"});
            var policy=control.IngestionPolicy(sender.Id);
            var assignment=policy.Assignment;
            if(!assignment.Enabled||assignment.License?.Allowed==false||!policy.Engines.Contains("sqlserver")||batch.CollectorId!=sender.Id||!assignment.Targets.Any(t=>t.Kind=="instance"&&t.DatabaseType=="sqlserver"&&t.Id==batch.TargetId&&string.Equals($"{t.Host}:{t.Port}",batch.Endpoint,StringComparison.OrdinalIgnoreCase)))return Results.StatusCode(403);
            if(!licensing.Status(control.LicensedInstanceCount()).Allowed)return Results.StatusCode(403);
            var duplicate=databaseEvents.Accept(batch,DateTimeOffset.UtcNow);
            return Results.Json(new BatchAcknowledgment(true,batch.BatchId,duplicate,"database-events"));
        }catch(BadHttpRequestException e){return Results.StatusCode(e.StatusCode);}catch(Exception e) when(e is JsonException or ArgumentException){return Results.BadRequest(new{error="invalid_database_events"});}
    });
    app.MapPost("/api/v1/agent/heartbeat",async(HttpRequest request)=>{var c=control.Authenticate(request.Headers.Authorization.ToString());if(c is null)return Results.Unauthorized();try{var h=await request.ReadFromJsonAsync<AgentHeartbeat>();if(h is null)return Results.BadRequest();control.Heartbeat(c.Id,h);control.RecordEngineCapabilities(c.Id,request.Headers["X-DBMonitor-Engines"].ToString());return Results.Ok();}catch(Exception e) when(e is JsonException or ArgumentException){return Results.BadRequest();}});
    app.MapPost("/api/v1/agent/diagnostics",async(HttpRequest request)=>{var c=control.Authenticate(request.Headers.Authorization.ToString());if(c is null)return Results.Unauthorized();try{var events=await request.ReadFromJsonAsync<List<DiagnosticEvent>>();if(events is null||events.Count>50||events.Any(e=>e is null||e.CollectorId!=c.Id||e.Component!="agent"||!e.Valid()))return Results.BadRequest();control.AddDiagnostics(events);control.Cleanup();return Results.Json(events.Select(e=>e.Id));}catch(Exception e) when(e is JsonException or ArgumentException){return Results.BadRequest();}});
}
log.Emit("service_started",fields:[("version",ProductVersion.Current)]);

bool Authorized(HttpRequest request, string token)
{
    var expected = Encoding.UTF8.GetBytes("Bearer " + token);
    var supplied = Encoding.UTF8.GetBytes(request.Headers.Authorization.ToString());
    return supplied.Length == expected.Length && CryptographicOperations.FixedTimeEquals(expected, supplied);
}
app.MapGet("/healthz", () => Results.Json(new { status = "ok", service = "DBMonitor Receiver", version = ProductVersion.Current }));
app.MapPost("/api/v1/batches", async (HttpRequest request, CancellationToken cancellation) =>
{
    var managed=control?.Authenticate(request.Headers.Authorization.ToString());
    var sender = control is null?settings.Collectors.FirstOrDefault(c => Authorized(request, collectorTokens[c.Id])):managed is null?null:new CollectorAccess(managed.Id,"",[]);
    if (sender is null){log.Emit("authentication_failed","warning");return Results.Unauthorized();}
    if(managed?.Enabled==false)return Results.StatusCode(403);
    var license=licensing.Status(control?.LicensedInstanceCount()??settings.Collectors.SelectMany(c=>c.TargetIds).Distinct().Count());
    if(!license.Allowed)return Results.Json(new{error="LICENSE_"+license.State.ToUpperInvariant(),message=license.Reason},statusCode:403);
    SampleBatch? batch;
    try { batch = await JsonSerializer.DeserializeAsync<SampleBatch>(request.Body, Wire.Json, cancellation); }
    catch (JsonException) { return Results.BadRequest(new { error = "invalid_json" }); }
    if (batch is null || batch.SchemaVersion != 1 || batch.CollectorId != sender.Id || batch.BatchId == Guid.Empty || batch.Mode is not ("live" or "self-test")) return Results.BadRequest(new { error = "invalid_batch" });
    if (batch.Targets is null || batch.Targets.Count > 20 || batch.Targets.Any(t => t is null) || batch.Targets.Select(t => t.Id).Distinct().Count() != batch.Targets.Count || (batch.Mode == "self-test" && batch.Targets.Count != 0)) return Results.BadRequest(new { error = "invalid_targets" });
    if (batch.Mode == "live" && (batch.Targets.Count == 0 || control is null && batch.Targets.Any(t => !sender.TargetIds.Contains(t.Id)))) return Results.StatusCode(StatusCodes.Status403Forbidden);
    List<(string Id,string Engine)> filteredTargets=[];
    if(control is not null&&batch.Mode=="live")
    {
        var policy=control.IngestionPolicy(sender.Id);
        if(!policy.Assignment.Enabled||policy.Assignment.License?.Allowed==false)return Results.StatusCode(403);
        List<TargetSnapshot> accepted=[];
        foreach(var target in batch.Targets)
        {
            var bound=policy.Assignment.Targets.FirstOrDefault(t=>t.Id==target.Id);
            if(bound is null||bound.Kind!=target.Kind||!string.Equals($"{bound.Host}:{bound.Port}",target.Endpoint,StringComparison.OrdinalIgnoreCase))return Results.StatusCode(403);
            if(!policy.Engines.Contains(bound.DatabaseType))
            {
                // A stale old binary may label its obsolete MySQL target as SQL
                // Server. Discard only that bound, unsupported target; never use
                // its reported engine or a batch header to regain eligibility.
                filteredTargets.Add((target.Id,bound.DatabaseType));
                continue;
            }
            if(bound.DatabaseType!=target.DatabaseType)return Results.StatusCode(403);
            accepted.Add(target with{SourceCollectorId=sender.Id});
        }
        batch=batch with{Targets=accepted};
    }
    var now = DateTimeOffset.UtcNow;
    if (batch.CollectedAt > now.AddMinutes(5) || batch.CollectedAt < now.AddHours(-25)) return Results.BadRequest(new { error = "outside_ingestion_window" });
    if (batch.Targets.Any(t => string.IsNullOrWhiteSpace(t.Endpoint) || t.Kind is not ("instance" or "listener") || t.ObservedAt > batch.CollectedAt.AddMinutes(1) || t.ObservedAt < now.AddHours(-25) || t.ConnectMilliseconds < 0)) return Results.BadRequest(new { error = "invalid_target_snapshot" });
    if (batch.Targets.Any(t => t.Queries is null || t.Queries.Count > 20 || t.Queries.Any(q => q is null || q.Rows is null || q.Rows.Count > 1000))) return Results.BadRequest(new { error = "query_limits" });
    if(batch.Targets.Any(t=>t.DatabaseType is not ("sqlserver" or "mysql")||t.DatabaseType=="mysql"&&(t.Kind!="instance"||t.Queries.Any(q=>q.Name is not ("identity" or "mysql_status" or "mysql_variables" or "mysql_replication" or "mysql_databases")))))return Results.BadRequest(new{error="invalid_engine_queries"});
    if(batch.Targets.Any(t=>t.Sampling is {Valid:false}||t.Queries.Any(q=>q.ObservedAt is { } time&&(time>t.ObservedAt.AddSeconds(30)||time<t.ObservedAt.AddMinutes(-15)))))return Results.BadRequest(new{error="invalid_query_time_or_sampling_profile"});
    if(batch.Targets.Any(t=>t.Kind=="listener"&&t.Queries.Any(q=>q.Name is not ("identity" or "auth"))))return Results.BadRequest(new{error="listener_query_scope"});
    // Body upload may have crossed the commercial deadline; check again before persistence.
    license=licensing.Status(control?.LicensedInstanceCount()??settings.Collectors.SelectMany(c=>c.TargetIds).Distinct().Count());
    if(!license.Allowed)return Results.Json(new{error="LICENSE_"+license.State.ToUpperInvariant(),message=license.Reason},statusCode:403);
    var payload = JsonSerializer.Serialize(batch, Wire.Json);
    await using var db = new SqliteConnection(connectionString);
    await db.OpenAsync(cancellation);
    using var transaction = db.BeginTransaction();
    using var command = db.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = "INSERT OR IGNORE INTO batches VALUES($collector,$batch,$mode,$collected,$received,$payload);";
    command.Parameters.AddWithValue("$collector", batch.CollectorId);
    command.Parameters.AddWithValue("$batch", batch.BatchId.ToString());
    command.Parameters.AddWithValue("$mode", batch.Mode);
    command.Parameters.AddWithValue("$collected", batch.CollectedAt.ToUniversalTime().ToString("O"));
    command.Parameters.AddWithValue("$received", now.ToString("O"));
    command.Parameters.AddWithValue("$payload", payload);
    var inserted = await command.ExecuteNonQueryAsync(cancellation);
    if(inserted>0&&batch.Mode=="live")canonical?.Accept(db,transaction,batch,now);
    command.Parameters.Clear();
    command.CommandText = "DELETE FROM batches WHERE collected_at < $cutoff;";
    command.Parameters.AddWithValue("$cutoff", now.AddDays(-7).ToString("O"));
    await command.ExecuteNonQueryAsync(cancellation);
    transaction.Commit();
    if(inserted>0)
        foreach(var target in filteredTargets)
            log.Emit("target_engine_filtered","warning",target:target.Id,batch:batch.BatchId.ToString(),fields:[("sourceCollector",sender.Id),("databaseType",target.Engine)]);
    log.Emit(inserted==0?"batch_duplicate":"batch_accepted",batch:batch.BatchId.ToString(),fields:[("sourceCollector",sender.Id),("count",batch.Targets.Count)]);
    return Results.Json(new BatchAcknowledgment(true, batch.BatchId, inserted == 0, batch.Mode));
});
app.MapGet("/api/v1/latest", async (HttpRequest request, CancellationToken cancellation) =>
{
    if (!Authorized(request, readerToken)) return Results.Unauthorized();
    var includeSelfTest = request.Query["includeSelfTest"] == "true";
    await using var db = new SqliteConnection(connectionString);
    await db.OpenAsync(cancellation);
    using var command = db.CreateCommand();
    command.CommandText = "SELECT payload FROM (SELECT payload, ROW_NUMBER() OVER(PARTITION BY collector_id,mode ORDER BY collected_at DESC,received_at DESC) rank FROM batches WHERE mode='live' OR $include=1) WHERE rank=1;";
    command.Parameters.AddWithValue("$include", includeSelfTest ? 1 : 0);
    await using var reader = await command.ExecuteReaderAsync(cancellation);
    var results = new List<object>();
    while (await reader.ReadAsync(cancellation))
    {
        var batch = JsonSerializer.Deserialize<SampleBatch>(reader.GetString(0), Wire.Json)!;
        var age = (DateTimeOffset.UtcNow - batch.CollectedAt).TotalSeconds;
        results.Add(new { batch, ageSeconds = Math.Max(0, age), freshness = age < -30 ? "clock_skew" : age > 180 ? "stale" : "fresh", targetFreshness = batch.Targets.Select(t => new { t.Id, ageSeconds = Math.Max(0, (DateTimeOffset.UtcNow - t.ObservedAt).TotalSeconds), freshness = t.ObservedAt > DateTimeOffset.UtcNow.AddSeconds(30) ? "clock_skew" : t.ObservedAt < DateTimeOffset.UtcNow.AddSeconds(-180) ? "stale" : "fresh" }) });
    }
    return Results.Json(new { pilot = true, items = results });
});
app.Run();

sealed record ReceiverSettings(string DatabasePath, string ReadTokenFile, List<CollectorAccess> Collectors,string? ControlDatabasePath=null);
sealed record CollectorAccess(string Id, string TokenFile, List<string> TargetIds);
