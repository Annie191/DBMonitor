using System.Text.Json;
using DBMonitor.Agent;
using DBMonitor.Contracts;
using DBMonitor.Portal;
using Microsoft.AspNetCore.DataProtection;

var passed=new List<string>();
void Check(string name,bool value){if(!value)throw new Exception("FAIL "+name);passed.Add(name);Console.WriteLine("PASS "+name);}
var clock=new ManualClock();var factory=new SessionFactory();var collector=new SqlCollector(factory,clock);
var target=new SqlTarget{Id="node",Host="no-real-sql.invalid"};
var first=await collector.Collect(target,CancellationToken.None);
for(var n=0;n<3;n++){clock.Advance(15);await collector.Collect(target,CancellationToken.None);}
Check("performance collected at every 15-second tick",factory.Count("file_io_counters")==4&&factory.Count("blocking")==4&&factory.Count("io_waits")==4);
Check("identity and boot are checked on every connection",factory.Count("identity")==4&&factory.Count("instances")==4);
Check("state and volume queried only once within first minute",factory.Count("databases")==1&&factory.Count("volume_capacity")==1);
Check("inventory and deadlock graph have separate slower schedules",factory.Count("auth")==1&&factory.Count("listeners")==1&&factory.Count("deadlock_reports")==1);
clock.Advance(15);var minute=await collector.Collect(target,CancellationToken.None);
Check("state refreshes at 60 seconds without refreshing inventory",factory.Count("databases")==2&&factory.Count("auth")==1);
Check("cached inventory carries original SQL timestamp",minute.Queries.Single(q=>q.Name=="auth").ObservedAt==first.Queries.Single(q=>q.Name=="auth").ObservedAt);
Check("cached successful inventory is usable at its documented interval",SamplingIntervals.Usable(minute,minute.Queries.Single(q=>q.Name=="auth")));
clock.Advance(240);await collector.Collect(target,CancellationToken.None);
Check("inventory refreshes at five minutes",factory.Count("auth")==2&&factory.Count("listeners")==2);
factory.Boot="restarted";clock.Advance(15);await collector.Collect(target,CancellationToken.None);
Check("SQL restart invalidates cached state before next state tick",factory.Count("auth")==3&&factory.Count("volume_capacity")==4);
factory.VolumeFailure=true;clock.Advance(60);var failed=await collector.Collect(target,CancellationToken.None);
Check("failed refresh replaces last good volume data",failed.Queries.Single(q=>q.Name=="volume_capacity") is {Status:"permission_denied",Rows.Count:0});
clock.Advance(15);var stillFailed=await collector.Collect(target,CancellationToken.None);
Check("cached failure retains original failure time",stillFailed.Queries.Single(q=>q.Name=="volume_capacity").ObservedAt==failed.Queries.Single(q=>q.Name=="volume_capacity").ObservedAt);
factory.Offline=true;clock.Advance(15);var offline=await collector.Collect(target,CancellationToken.None);
Check("SQL disconnection contains no cached healthy rows",!offline.Connected&&offline.Queries.Count==0);
factory.Offline=false;factory.VolumeFailure=false;clock.Advance(15);var recovered=await collector.Collect(target,CancellationToken.None);
Check("reconnection refreshes inventory immediately",recovered.Queries.All(q=>q.ObservedAt==recovered.ObservedAt));
var other=target with{Host="other-no-real-sql.invalid"};clock.Advance(15);var changed=await collector.Collect(other,CancellationToken.None);
Check("endpoint changes cannot reuse another endpoint's cache",changed.Queries.All(q=>q.ObservedAt==changed.ObservedAt));
collector.RetainTargets([other]);clock.Advance(15);var readded=await collector.Collect(target,CancellationToken.None);
Check("removed target cache is discarded",readded.Queries.All(q=>q.ObservedAt==readded.ObservedAt));
factory.Executed.Clear();clock.Advance(15);var listener=await collector.Collect(target with{Id="listener",Kind="listener"},CancellationToken.None);
Check("Listener never runs instance performance queries",listener.Queries.Select(q=>q.Name).ToHashSet().SetEquals(["identity","auth"]));
using(var cancelled=new CancellationTokenSource()){
    cancelled.Cancel();bool threw=false;try{await collector.Collect(target,cancelled.Token);}catch(OperationCanceledException){threw=true;}
    Check("service cancellation propagates without fabricated SQL failure",threw);
}
Check("worker subtracts collection duration from interval",Worker.NextDelay(15,TimeSpan.FromSeconds(4))==TimeSpan.FromSeconds(11));
Check("overrun never starts overlapping or catch-up storm",Worker.NextDelay(15,TimeSpan.FromSeconds(20))==TimeSpan.FromSeconds(1));
Check("legacy interval becomes state cadence and performance stays 15",SamplingIntervals.FromLegacyInterval(60)==new SamplingIntervals(15,60,300));
Check("stale cache and future query time cannot be treated as valid",!SamplingIntervals.Usable(first,first.Queries[0] with{ObservedAt=first.ObservedAt.AddMinutes(-20)})&&!SamplingIntervals.Usable(first,first.Queries[0] with{ObservedAt=first.ObservedAt.AddMinutes(1)}));
var legacy=JsonSerializer.Deserialize<TargetSnapshot>("{\"id\":\"node\",\"endpoint\":\"local\",\"kind\":\"instance\",\"connected\":true,\"observedAt\":\"2026-11-02T00:00:00Z\",\"connectMilliseconds\":1,\"errorNumber\":null,\"queries\":[{\"name\":\"databases\",\"status\":\"ok\",\"errorNumber\":null,\"rows\":[]}]}",Wire.Json)!;
Check("old Agent payload without profile or query times remains readable",legacy.Sampling is null&&SamplingIntervals.Usable(legacy,legacy.Queries[0]));
var legacyAssignment=JsonSerializer.Deserialize<AgentAssignment>("{\"revision\":1,\"enabled\":true,\"intervalSeconds\":60,\"targets\":[]}",Wire.Json)!;
Check("old server assignment defaults to complete-snapshot mode",legacyAssignment.SamplingVersion==0);
factory.Executed.Clear();
await collector.Collect(target,CancellationToken.None,layered:false);clock.Advance(15);
var complete=await collector.Collect(target,CancellationToken.None,layered:false);
Check("legacy server receives complete uncached snapshots without a profile",complete.Sampling is null&&factory.Count("auth")==2&&factory.Count("databases")==2&&complete.Queries.All(q=>q.ObservedAt==complete.ObservedAt));

var directory=Path.GetFullPath(Path.Combine(".local","layered-checks",Guid.NewGuid().ToString("N")));Directory.CreateDirectory(directory);
var settings=new PortalSettings(Path.Combine(directory,"unused.db"),directory,"test","test","","",210000,[new("node","Isolated node","local","instance")]);
var protection=DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(directory,"keys")));
var store=new AlertStore(settings,protection);var engine=new AlertEngine(settings);var now=DateTimeOffset.UtcNow.AddMinutes(-10);
Dictionary<string,object?> Row(params (string,object?)[] values)=>values.ToDictionary(v=>v.Item1,v=>v.Item2);
QueryResult Q(string name,DateTimeOffset time,params Dictionary<string,object?>[] rows)=>new(name,"ok",null,rows,time);
Dictionary<string,object?> File(int id,long count,long stall)=>Row(("database_id",5),("database_name","DemoDb"),("file_id",id),("num_of_writes",count),("io_stall_write_ms",stall),("num_of_reads",count),("io_stall_read_ms",stall));
TargetSnapshot Sample(DateTimeOffset at,long operations,long stalls)=>new("node","local","instance",true,at,1,null,[
    Q("instances",at,Row(("sqlserver_start_time","same-boot"))),
    Q("file_io_counters",at,File(1,10000+operations*999,20000+operations*1998),File(2,100+operations,200+stalls)),
    Q("blocking",at),Q("io_waits",at),
    Q("session_context",at,Row(("session_id",71),("sql_source","current_statement"),("host_name","fake-app"),("login_name","demo-user"),("sql_text","INSERT dbo.Demo VALUES ('hidden-value')"),("captured_at",at.ToString("O"))))],SourceCollectorId:"agent-a",Sampling:new());
var before=Sample(now,0,0);var spike=Sample(now.AddSeconds(15),1,500);
SampleBatch Batch(TargetSnapshot t)=>new(1,Guid.NewGuid(),"test","live",t.ObservedAt,[t]);
var signals=engine.Evaluate(Batch(spike),Batch(before),store.Rules());
Check("instance weighted average can hide one very slow file",AlertEngine.WriteLatency(spike,before).Value<20);
Check("single-file write and read spikes survive dilution",signals.Single(s=>s.RuleId=="file_write_spike") is {Bad:true,Value:500}&&signals.Single(s=>s.RuleId=="file_read_spike").Bad==true);
Check("old sustained latency rule does not mislabel aggregate",signals.Single(s=>s.RuleId=="write_latency").Bad==false);
var writeSignal=signals.Single(s=>s.RuleId=="file_write_spike");store.Apply([writeSignal],spike.ObservedAt,false);
int Count()=>JsonSerializer.SerializeToElement(store.Search(now.AddMinutes(-1),now.AddMinutes(5),null,null,null,null,null,1)).GetProperty("total").GetInt32();
Check("one short spike creates a durable alert without three minutes",Count()==1);
Check("spike evidence has client and sanitized SQL",writeSignal.Evidence?.Single().Sessions.Single() is {} session&&session["host_name"]?.ToString()=="fake-app"&&!session["sql_text"]!.ToString()!.Contains("hidden-value"));
var ordinary=Sample(now.AddSeconds(30),2,502);var ordinary2=Sample(now.AddSeconds(45),3,504);
store.Apply(engine.Evaluate(Batch(ordinary),Batch(spike),store.Rules()).Where(s=>s.RuleId=="file_write_spike").ToList(),ordinary.ObservedAt,false);
store.Apply(engine.Evaluate(Batch(ordinary2),Batch(ordinary),store.Rules()).Where(s=>s.RuleId=="file_write_spike").ToList(),ordinary2.ObservedAt,false);
var search=JsonSerializer.SerializeToElement(store.Search(now.AddMinutes(-1),now.AddMinutes(5),"resolved",null,null,null,null,1));
Check("two healthy intervals resolve while retaining spike history",search.GetProperty("total").GetInt32()==1);
var incident=search.GetProperty("items")[0].GetProperty("id").GetString()!;
Check("resolved spike retains its original SQL evidence",JsonSerializer.SerializeToElement(store.Detail(incident)).GetProperty("evidence").GetArrayLength()==1);
var stalled=spike with{Queries=[..spike.Queries.Where(q=>q.Name is not ("io_waits" or "blocking")),Q("io_waits",spike.ObservedAt,Row(("session_id",71),("database_id",5),("wait_type","WRITELOG"),("wait_time",8000))),Q("blocking",spike.ObservedAt,Row(("session_id",71),("database_id",5),("total_elapsed_time",22000),("wait_time",8000)))]};
var stalledSignals=engine.Evaluate(Batch(stalled),Batch(before),store.Rules());
Check("in-flight log stall alerts before any completed slow write",stalledSignals.Single(s=>s.RuleId=="io_wait") is {Bad:true,Value:8});
Check("long request warns before typical 30-second command timeout",stalledSignals.Single(s=>s.RuleId=="request_duration") is {Bad:true,Value:22});
Check("wait evidence only refers to matching observed session",stalledSignals.Single(s=>s.RuleId=="io_wait").Evidence?.Single().Sessions.Single()["session_id"]?.ToString()=="71");
var healthRequest=Row(("session_id",58),("database_id",1),("command","EXECUTE"),("wait_type","SP_SERVER_DIAGNOSTICS_SLEEP"),("total_elapsed_time",510992925));
var healthOnly=spike with{Queries=[..spike.Queries.Where(q=>q.Name!="blocking"),Q("blocking",spike.ObservedAt,healthRequest)]};
Check("Always On diagnostic sleep is not an application duration warning",engine.Evaluate(Batch(healthOnly),Batch(before),store.Rules()).Single(s=>s.RuleId=="request_duration").Bad==false);
var mixed=stalled with{Queries=[..stalled.Queries.Where(q=>q.Name!="blocking"),Q("blocking",stalled.ObservedAt,healthRequest,Row(("session_id",71),("total_elapsed_time",22000),("command","INSERT")))]};
var mixedSignal=engine.Evaluate(Batch(mixed),Batch(before),store.Rules()).Single(s=>s.RuleId=="request_duration");
Check("diagnostic sleep cannot hide a real long-running application request",mixedSignal is{Bad:true,Value:22});
Check("duration evidence follows the filtered application session",mixedSignal.Evidence?.Single().Sessions.Single()["session_id"]?.ToString()=="71");
foreach(var command in new[]{"BACKUP DATABASE","RESTORE DATABASE"}){
 var maintenance=spike with{Queries=[..spike.Queries.Where(q=>q.Name!="blocking"),Q("blocking",spike.ObservedAt,Row(("command",command),("total_elapsed_time",510992925)))]};
 Check("legacy snapshot "+command+" is excluded from application duration",engine.Evaluate(Batch(maintenance),Batch(before),store.Rules()).Single(s=>s.RuleId=="request_duration").Bad==false);
}
Check("new wait rule is unknown for old Agents without wait query",engine.Evaluate(Batch(before with{Queries=before.Queries.Where(q=>q.Name!="io_waits").ToList()}),null,store.Rules()).Single(s=>s.RuleId=="io_wait").Bad is null);
Check("disconnected target cannot report healthy wait state",engine.Evaluate(Batch(before with{Connected=false,Queries=[]}),null,store.Rules()).Single(s=>s.RuleId=="io_wait").Bad is null);
Check("source switch invalidates per-file delta",AlertEngine.PeakFileLatency(spike with{SourceCollectorId="agent-b"},before,"write",100).Bad is null);
var reset=before with{ObservedAt=spike.ObservedAt,Queries=[Q("instances",spike.ObservedAt,Row(("sqlserver_start_time","reboot"))),spike.Queries[1]]};
Check("restart invalidates per-file delta",AlertEngine.PeakFileLatency(reset,before,"write",100).Bad is null);
Check("long sampling gap invalidates per-file delta",AlertEngine.PeakFileLatency(spike with{ObservedAt=now.AddMinutes(5)},before,"write",100).Bad is null);
Check("no operations yields no invented latency",AlertEngine.PeakFileLatency(Sample(now.AddSeconds(15),0,0),before,"write",100) is {Bad:false,Value:null});

// Three copies of one minute-level measurement must not trigger a two-sample rule.
for(var n=0;n<3;n++)store.Apply([new("disk_space","cached","Cached volume",true,12,"capacity",ObservedAt:now)],now.AddSeconds(n*15),false);
Check("reused metadata never advances consecutive alert counter",Count()==1);
store.Apply([new("disk_space","cached","Cached volume",true,12,"capacity",ObservedAt:now.AddSeconds(60))],now.AddSeconds(60),false);
Check("next actual state measurement can complete the streak",Count()==2);
using(var db=store.Open()){
    using var sql=db.CreateCommand();sql.CommandText="DELETE FROM rules WHERE id IN ('file_write_spike','file_read_spike','io_wait','request_duration');UPDATE rules SET config=json_set(config,'$.threshold',55,'$.triggerSamples',4,'$.enabled',json('false')) WHERE id='write_latency'";sql.ExecuteNonQuery();
}
var migrated=new AlertStore(settings,protection);
Check("upgrade adds missing rules without replacing existing custom rules",migrated.Rules().Count==AlertRule.Defaults().Count&&migrated.Rules().Single(r=>r.Id=="write_latency") is {Threshold:55,TriggerSamples:4,Enabled:false});
Check("upgrade preserves existing incident evidence",JsonSerializer.SerializeToElement(migrated.Detail(incident)).GetProperty("evidence").GetArrayLength()==1);
Check("test never enables external notifications",migrated.Channels().All(c=>!c.Enabled));
System.IO.File.WriteAllText(Path.Combine(directory,"report.json"),JsonSerializer.Serialize(new{checks=passed,externalMessages=0,realSqlQueries=0}));
Console.WriteLine($"{passed.Count} layered sampling checks passed; real SQL queries: 0; external messages: 0.");

sealed class ManualClock:TimeProvider
{
    DateTimeOffset current=DateTimeOffset.UtcNow;long tick;
    public override DateTimeOffset GetUtcNow()=>current;
    public override long GetTimestamp()=>tick;
    public override long TimestampFrequency=>TimeSpan.TicksPerSecond;
    public void Advance(int seconds){current=current.AddSeconds(seconds);tick+=TimeSpan.FromSeconds(seconds).Ticks;}
}
sealed class SessionFactory:ISqlQuerySessionFactory
{
    public List<string> Executed=[];public string Boot="first-boot";public bool VolumeFailure,Offline;
    public int Count(string name)=>Executed.Count(n=>n==name);
    public Task<ISqlQuerySession> Open(SqlTarget target,CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if(Offline)throw new IOException("simulated SQL connection failure");
        return Task.FromResult<ISqlQuerySession>(new Session(this));
    }
    sealed class Session(SessionFactory owner):ISqlQuerySession
    {
        public Task<QueryResult> Execute(string name,string sql,CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();owner.Executed.Add(name);
            IReadOnlyList<Dictionary<string,object?>> rows=name switch{
                "identity"=>[new(){["server_name"]="same-server",["physical_host"]="same-host"}],
                "instances"=>[new(){["sqlserver_start_time"]=owner.Boot}],_=>[]};
            return Task.FromResult(new QueryResult(name,name=="volume_capacity"&&owner.VolumeFailure?"permission_denied":"ok",null,rows));
        }
        public ValueTask DisposeAsync()=>ValueTask.CompletedTask;
    }
}
