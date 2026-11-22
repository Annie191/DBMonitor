using System.Text.Json;
using DBMonitor.Contracts;
using DBMonitor.Infrastructure;
using DBMonitor.Portal;
using Microsoft.Data.Sqlite;

var root = Path.GetFullPath(Path.Combine(".local", "history-summary-checks", Guid.NewGuid().ToString("N")));
Directory.CreateDirectory(root);
var checks = new List<string>();
void Check(string name, bool ok) { if (!ok) throw new Exception(name); checks.Add(name); Console.WriteLine("PASS " + name); }
var end = DateTimeOffset.Parse("2026-11-02T10:00:00Z");
var start = end.AddHours(-1);
TargetSnapshot Sample(int second, double? counter = 100, double? pending = 0, string source = "a", string boot = "boot", bool connected = true) =>
    new("node", "node:1433", "instance", connected, start.AddSeconds(second), 1, null,
        [new("instances", "ok", null, [new() { ["sqlserver_start_time"] = boot }]),
         new("performance_counters", counter is null ? "error" : "ok", null,
            [new() { ["counter_name"] = "Number of Deadlocks/sec", ["instance_name"] = "_Total", ["cntr_type"] = 272696576, ["cntr_value"] = counter }]),
         new("io_pending", pending is null ? "error" : "ok", null, [new() { ["oldest_pending_ms"] = pending }])], source, new());
async Task<JsonElement> History(IEnumerable<TargetSnapshot> samples, bool fleet = true, int hours = 1, Action<SqliteConnection>? edit = null)
{
    var path = Path.Combine(root, Guid.NewGuid().ToString("N") + ".db");
    using (var db = new SqliteConnection("Data Source=" + path))
    {
        db.Open();
        ControlStore.Run(db, null, "CREATE TABLE canonical_samples(target_id TEXT,observed_at TEXT,payload TEXT); CREATE TABLE batches(collector_id TEXT,mode TEXT,collected_at TEXT,payload TEXT)");
        using var tx = db.BeginTransaction();
        foreach (var s in samples)
        {
            ControlStore.Run(db, tx, "INSERT INTO canonical_samples VALUES($id,$time,$payload)", ("$id", s.Id), ("$time", s.ObservedAt.ToString("O")), ("$payload", JsonSerializer.Serialize(s, Wire.Json)));
            ControlStore.Run(db, tx, "INSERT INTO batches VALUES('a','live',$time,$payload)", ("$time", s.ObservedAt.ToString("O")),
                ("$payload", JsonSerializer.Serialize(new SampleBatch(1, Guid.NewGuid(), "a", "live", s.ObservedAt, [s]), Wire.Json)));
        }
        tx.Commit();
        edit?.Invoke(db);
    }
    var settings = new PortalSettings(path, root, "a", "admin", "", "", 210000, [], fleet ? Path.Combine(root, "control.db") : null);
    return JsonSerializer.SerializeToElement(await new SnapshotStore(settings, new FixedClock(end)).History("node", hours, default), Wire.Json);
}
JsonElement Metric(JsonElement result, string metric) => result.GetProperty("summary").GetProperty(metric);
double? Value(JsonElement result, string metric) => Metric(result, metric).GetProperty("value").ValueKind == JsonValueKind.Null ? null : Metric(result, metric).GetProperty("value").GetDouble();
bool Partial(JsonElement result, string metric) => Metric(result, metric).GetProperty("partial").GetBoolean();
var normal = Enumerable.Range(-1, 242).Select(i => Sample(i * 15,
    100 + (i >= 20 ? 1 : 0) + (i >= 21 ? 1 : 0) + (i >= 22 ? 1 : 0) + (i >= 23 ? 2 : 0) + (i >= 24 ? 1 : 0), i == 30 ? 129 : 0)).ToList();
var result = await History(normal);
Check("deadlock count is 6 with a latest interval of zero", Value(result,"deadlocks") == 6 && result.GetProperty("points")[240].GetProperty("deadlocks").GetDouble() == 0);
Check("pending peak is 129 with a latest gauge of zero", Value(result,"pendingIoMs") == 129 && result.GetProperty("points")[240].GetProperty("pendingIoMs").GetDouble() == 0);
Check("peak time identifies the actual observed point", Metric(result,"pendingIoMs").GetProperty("peakAt").GetDateTimeOffset() == start.AddSeconds(450));
Check("normal cadence covers the complete period", !Partial(result,"deadlocks") && !Partial(result,"pendingIoMs") && Metric(result,"deadlocks").GetProperty("coverageSeconds").GetDouble() == 3600);
var duplicate = await History(normal.Concat([normal[24]]));
Check("duplicate timestamps do not double count", Value(duplicate,"deadlocks") == 6 && duplicate.GetProperty("points").GetArrayLength() == 241);
var boundary = await History([Sample(-7,100,999), Sample(8,105,3), Sample(23,106,0), Sample(3615,110,1000)]);
Check("left crossing interval excluded and future sample excluded", Value(boundary,"deadlocks") == 1 && Value(boundary,"pendingIoMs") == 3 && boundary.GetProperty("points").GetArrayLength() == 2);
Check("chart retains crossing interval while summary excludes it", boundary.GetProperty("points")[0].GetProperty("deadlocks").GetDouble() == 5);
Check("range uses one frozen clock", result.GetProperty("rangeStart").GetDateTimeOffset() == start && result.GetProperty("rangeEnd").GetDateTimeOffset() == end);
var empty = await History([]);
Check("empty period stays unknown", Value(empty,"deadlocks") is null && Value(empty,"pendingIoMs") is null && Partial(empty,"deadlocks"));
var missing = await History([Sample(0,null,null),Sample(15,null,null)]);
Check("query failures stay unknown", Value(missing,"deadlocks") is null && Value(missing,"pendingIoMs") is null);
var zero = await History([Sample(0),Sample(15)]);
Check("real zeros remain zero but short coverage is disclosed", Value(zero,"deadlocks") == 0 && Value(zero,"pendingIoMs") == 0 && Partial(zero,"deadlocks") && Partial(zero,"pendingIoMs"));
var reset = await History([Sample(0,100),Sample(15,102),Sample(30,0),Sample(45,1)]);
Check("counter reset excluded instead of subtracting historical counts", Value(reset,"deadlocks") == 3 && Metric(reset,"deadlocks").GetProperty("missingCount").GetInt32() == 1);
var changed = await History([Sample(0,100),Sample(15,102),Sample(30,500,source:"b"),Sample(45,501,source:"b")]);
Check("source switch does not inflate deadlock count", Value(changed,"deadlocks") == 3 && Partial(changed,"deadlocks"));
var restarted = await History([Sample(0,100),Sample(15,102),Sample(30,500,boot:"new"),Sample(45,501,boot:"new")]);
Check("SQL restart breaks the interval", Value(restarted,"deadlocks") == 3 && Metric(restarted,"deadlocks").GetProperty("missingCount").GetInt32() == 1);
var gap = await History([Sample(0,100),Sample(15,102),Sample(240,500),Sample(255,501)]);
Check("gap over 180 seconds is excluded", Value(gap,"deadlocks") == 3 && Partial(gap,"pendingIoMs"));
var bridged = await History(normal.Where(s => s.ObservedAt != start.AddSeconds(315) && s.ObservedAt != start.AddSeconds(330)));
Check("valid counter delta bridges two lost polls", Value(bridged,"deadlocks") == 6 && !Partial(bridged,"deadlocks"));
Check("gauge marks missed polls as incomplete", Partial(bridged,"pendingIoMs"));
var failed = await History(normal.Select(s => s.ObservedAt == start.AddSeconds(1200) ? Sample(1200,null,null) : s));
Check("isolated metric failure marks both period statistics incomplete", Partial(failed,"deadlocks") && Partial(failed,"pendingIoMs"));
var offline = await History(normal.Select(s => s.ObservedAt == end ? Sample(3600,106,999,connected:false) : s));
Check("disconnected sample cannot add an I/O peak", Value(offline,"pendingIoMs") == 129 && Partial(offline,"pendingIoMs"));
var old = await History(normal.Where(s => s.ObservedAt <= end.AddMinutes(-10)));
Check("stale samples preserve history with incomplete coverage", Value(old,"deadlocks") == 6 && Value(old,"pendingIoMs") == 129 && Partial(old,"deadlocks"));
var day = await History(Enumerable.Range(-5521,5762).Select(i => Sample(i*15)), fleet:false, hours:24);
Check("legacy 24 hour history supports 15 second sampling beyond old 1600 cap", day.GetProperty("points").GetArrayLength() == 5761 && !day.GetProperty("truncated").GetBoolean() && !Partial(day,"deadlocks"));
var capped = await History(Enumerable.Range(-55200,58801).Select(i => Sample(i)), hours:24);
Check("retrieval cap is explicit and never claims complete history", capped.GetProperty("truncated").GetBoolean() && Partial(capped,"deadlocks") && Partial(capped,"pendingIoMs"));
var legacy = await History(normal, fleet:false);
Check("legacy and canonical aggregation agree", Value(legacy,"deadlocks") == 6 && Value(legacy,"pendingIoMs") == 129);
var foreign = await History(normal.Concat([Sample(30,10000,9999) with {Id="other"}]));
Check("canonical target isolation", Value(foreign,"deadlocks") == 6 && Value(foreign,"pendingIoMs") == 129);
TargetSnapshot RichSample(int second, int n) => Sample(second,100+n) with {Queries = [
    new("identity","ok",null,[new(){["server_name"]="node",["physical_host"]="host"}]),
    new("instances","ok",null,[new(){["sqlserver_start_time"]="boot",["physical_memory_in_use_kb"]=65536}]),
    new("performance_counters","ok",null,[
        new(){["counter_name"]="Number of Deadlocks/sec",["instance_name"]="_Total",["cntr_type"]=272696576,["cntr_value"]=100+n},
        new(){["counter_name"]="Batch Requests/sec",["cntr_type"]=272696576,["cntr_value"]=n*30},
        new(){["counter_name"]="User Connections",["cntr_type"]=65792,["cntr_value"]=7}]),
    new("file_io_counters","ok",null,Enumerable.Range(1,2).Select(id=>new Dictionary<string,object?>{
        ["database_id"]=5,["file_id"]=id,["num_of_reads"]=n*id*2,["num_of_writes"]=n*id*4,
        ["io_stall_read_ms"]=n*id*10,["io_stall_write_ms"]=n*id*40,
        ["num_of_bytes_read"]=n*id*8192,["num_of_bytes_written"]=n*id*16384}).ToList()),
    new("io_pending","ok",null,[new(){["oldest_pending_ms"]=n==2?321:0}]),
    new("volume_capacity","ok",null,[new(){["volume_mount_point"]="E:\\",["total_bytes"]=100000,["available_bytes"]=25000}]),
    new("session_context","ok",null,[new(){["sql_text"]=new string('x',65536)}]) ]};
var rich = Enumerable.Range(0,4).Select(i=>RichSample(i*15,i)).ToArray();
var metrics = await History(rich);
var point = metrics.GetProperty("points")[1];
Check("metric projection preserves batch, file I/O, memory and connection values",
    point.GetProperty("batchRate").GetDouble()==2 && point.GetProperty("readLatency").GetDouble()==5 &&
    point.GetProperty("writeLatency").GetDouble()==10 && point.GetProperty("ioMiB").GetDouble()==(3d*24576/15/1048576) &&
    point.GetProperty("memoryMiB").GetDouble()==64 && point.GetProperty("connections").GetDouble()==7 &&
    point.GetProperty("diskFreePercent").GetDouble()==25);
Check("irrelevant SQL payload never appears in trend output", !metrics.GetRawText().Contains(new string('x',128)));
var richLegacy = await History(rich,fleet:false);
Check("all legacy and canonical chart fields match", JsonElement.DeepEquals(metrics,richLegacy));
var reordered = await History(rich,fleet:false,edit:db=>ControlStore.Run(db,null,
    "UPDATE batches SET collected_at=CASE rowid WHEN 1 THEN $a WHEN 2 THEN $b WHEN 3 THEN $c ELSE $d END",
    ("$a",start.AddSeconds(90).ToString("O")),("$b",start.AddSeconds(60).ToString("O")),
    ("$c",start.AddSeconds(30).ToString("O")),("$d",start.AddSeconds(15).ToString("O"))));
Check("legacy target observation order is independent of batch collection order", JsonElement.DeepEquals(metrics,reordered));
var identityChange = await History(rich.Select((s,i)=>i<2?s:s with {Queries=s.Queries.Select(q=>q.Name=="identity"?q with{Rows=[new(){["server_name"]="node",["physical_host"]="other-host"}]}:q).ToList()}));
Check("projected identity still breaks deltas on physical-host changes",identityChange.GetProperty("points")[2].GetProperty("batchRate").ValueKind==JsonValueKind.Null);
var staleMetric = await History(rich.Select(s=>s with{Queries=s.Queries.Select(q=>q with{ObservedAt=s.ObservedAt.AddMinutes(-10)}).ToList()}));
Check("projected query observation times still invalidate stale cached metrics",staleMetric.GetProperty("points").EnumerateArray().All(p=>p.GetProperty("deadlocks").ValueKind==JsonValueKind.Null&&p.GetProperty("diskFreePercent").ValueKind==JsonValueKind.Null));
var changedFiles = await History(rich.Select((s,i)=>i!=2?s:s with{Queries=s.Queries.Select(q=>q.Name=="file_io_counters"?q with{Rows=q.Rows.Take(1).ToList()}:q).ToList()}));
Check("file-set changes invalidate I/O deltas",changedFiles.GetProperty("points")[2].GetProperty("readLatency").ValueKind==JsonValueKind.Null&&changedFiles.GetProperty("points")[3].GetProperty("ioMiB").ValueKind==JsonValueKind.Null);
using var canceled = new CancellationTokenSource(); canceled.Cancel();
var wasCanceled=false;
try{await new SnapshotStore(new(Path.Combine(root,"unused.db"),root,"a","admin","","",210000,[])).History("node",24,canceled.Token);}
catch(OperationCanceledException){wasCanceled=true;}
Check("already canceled history stops before opening data",wasCanceled);
var replayPath=Path.Combine(root,"stream-replay.db");
var replayIds=Enumerable.Range(0,301).Select(i=>new Guid(i,0,0,new byte[8])).ToArray();
using(var db=new SqliteConnection("Data Source="+replayPath))
{
    db.Open();ControlStore.Run(db,null,"CREATE TABLE batches(collector_id TEXT,batch_id TEXT,mode TEXT,collected_at TEXT,payload TEXT)");
    using var tx=db.BeginTransaction();
    for(var i=300;i>=0;i--)
    {
        var batch=new SampleBatch(1,replayIds[i],"a","live",end,[Sample(3600)]);
        ControlStore.Run(db,tx,"INSERT INTO batches VALUES('a',$id,'live',$at,$payload)",("$id",batch.BatchId.ToString()),("$at",end.ToString("O")),("$payload",JsonSerializer.Serialize(batch,Wire.Json)));
    }
    tx.Commit();
}
var replaySource=new AlertSource(new(replayPath,root,"a","admin","","",210000,[]));
var replayed=new List<Guid>();
await foreach(var b in replaySource.After(new(start.ToString("O"),""),default))replayed.Add(b.BatchId);
Check("streamed alert replay preserves time and batch ordering with a 300-row budget",replayed.SequenceEqual(replayIds.Take(300)));
replayed.Clear();
await foreach(var b in replaySource.After(new(end.ToString("O"),replayIds[299].ToString()),default))replayed.Add(b.BatchId);
Check("alert replay resumes after the committed batch without skips or duplicates",replayed.SequenceEqual(replayIds.Skip(300)));
var replayCanceled=false;
try{await foreach(var b in replaySource.After(new(start.ToString("O"),""),canceled.Token))throw new Exception("unexpected batch");}
catch(OperationCanceledException){replayCanceled=true;}
Check("streamed alert replay respects cancellation",replayCanceled);
File.WriteAllText(Path.Combine(root,"results.json"), JsonSerializer.Serialize(new {passed=checks.Count,checks},Wire.Json));
Console.WriteLine($"{checks.Count} history checks passed. {root}");

sealed class FixedClock(DateTimeOffset now) : TimeProvider { public override DateTimeOffset GetUtcNow() => now; }
