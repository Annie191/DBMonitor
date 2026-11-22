using System.Text.Json;
using DBMonitor.Agent;
using DBMonitor.Contracts;
using DBMonitor.Portal;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;

var checks=new List<string>();
void Check(string name,bool ok){if(!ok)throw new Exception("FAIL "+name);checks.Add(name);Console.WriteLine("PASS "+name);}
void Reject(string name,Action action){try{action();}catch(ArgumentException){Check(name,true);return;}throw new Exception("FAIL "+name);}
Dictionary<string,object?> Row(params (string,object?)[] values)=>values.ToDictionary(p=>p.Item1,p=>p.Item2);
var now=DateTimeOffset.UtcNow.AddSeconds(-10);
var a=new PortalTarget("node-a","A","a.invalid:1433","instance");
var b=new PortalTarget("node-b","B","b.invalid:1433","instance");
var jobId=Guid.NewGuid().ToString();var otherJob=Guid.NewGuid().ToString();
var p=new BackupPolicy{TargetId=a.Id,Endpoint=a.Endpoint,Enabled=true,JobIds=[jobId]};
QueryResult Q(string name,params Dictionary<string,object?>[] rows)=>new(name,"ok",null,rows,now);
Dictionary<string,object?> Database(double? full=3600,double? diff=3600,double? log=1800,int id=5,string name="DBTEST",bool ag=false)=>Row(
    ("database_id",id),("database_name",name),("state_desc","ONLINE"),("recovery_model_desc","FULL"),("family_guid","family"),
    ("ag_group_id",ag?"group":null),("ag_database_id",ag?"group-db":null),("ag_replica_count",ag?2:0),
    ("full_age_seconds",full),("full_finish_local",full is null?null:"2026-11-10T10:00:00"),("full_copy_only",false),
    ("diff_age_seconds",diff),("diff_finish_local",diff is null?null:"2026-11-10T10:00:00"),("diff_backup_type","I"),
    ("log_age_seconds",log),("log_finish_local",log is null?null:"2026-11-10T10:30:00"));
Dictionary<string,object?> Job(int status=1,bool enabled=true,bool running=false,double seconds=0)=>Row(
    ("row_kind","job"),("job_id",jobId),("job_name","Nightly backup"),("enabled",enabled),("last_run_status",status),
    ("last_run_id",1),("is_running",running),("running_seconds",seconds),("sql_message_id",0));
TargetSnapshot Sample(PortalTarget target,Dictionary<string,object?>? row=null,params Dictionary<string,object?>[] jobs)=>new(target.Id,target.Endpoint,"instance",true,now,1,null,
    [Q("identity",Row(("server_name",target.Name))),Q("backup_inventory",row??Database()),Q("backup_jobs",[..jobs,Row(("row_kind","service"),("agent_running",true))]),Q("backup_history"),Q("backup_running")],Sampling:new());
BackupView View(TargetSnapshot sample,BackupPolicy? policy=null,IReadOnlyList<TargetSnapshot>? peers=null,IReadOnlyList<PortalTarget>? expected=null)=>BackupEvaluation.View(a,expected??[a,b],peers??[sample],policy??p,now);
List<AlertSignal> Signals(TargetSnapshot sample,BackupPolicy? policy=null,HashSet<string>? failures=null)=>BackupEvaluation.Signals(View(sample,policy),sample,failures??[]);
AlertSignal Signal(TargetSnapshot sample,string rule)=>Signals(sample).Single(s=>s.RuleId==rule);

Check("default cycles match weekly/daily/30 minutes and require explicit activation",new BackupPolicy() is{Enabled:false,FullHours:168,DiffHours:24,LogMinutes:30});
Reject("negative interval rejected",()=> (p with{FullHours=-1}).Validate());
Reject("invalid job identifier rejected",()=> (p with{JobIds=["not-a-guid"]}).Validate());
Reject("nonfinite interval rejected",()=> (p with{LogMinutes=double.NaN}).Validate());
Reject("run threshold cannot be zero",()=> (p with{MaxRunMinutes=0}).Validate());
var normal=Sample(a,jobs:[Job()]);var d=View(normal).Databases.Single();
Check("recent full/diff/log are healthy",d.Full.Bad==false&&d.Differential.Bad==false&&d.Log.Bad==false);
Check("age threshold includes grace and exact boundary",View(Sample(a,Database(log:3600))).Databases[0].Log.Bad==false&&View(Sample(a,Database(log:3601))).Databases[0].Log.State=="overdue");
Check("weekly full overdue",View(Sample(a,Database(full:193*3600))).Databases[0].Full.State=="overdue");
Check("daily differential overdue",View(Sample(a,Database(diff:27*3600))).Databases[0].Differential.State=="overdue");
Check("no successful history becomes missing only with coverage",View(Sample(a,Database(full:null))).Databases[0].Full.State=="missing");
var simple=Database();simple["recovery_model_desc"]="SIMPLE";
Check("SIMPLE excludes transaction log check",View(Sample(a,simple)).Databases[0].Log.State=="not_applicable");
Check("system databases excluded by default",!View(Sample(a,Database(id:1,name:"master"))).Databases[0].Monitored);
Check("master never requires differential",View(Sample(a,Database(id:1,name:"master")),p with{IncludeSystemDatabases=true}).Databases[0].Differential.State=="not_applicable");
Check("explicit exclusion disables overdue checking",View(Sample(a,Database(full:null)),p with{ExcludedDatabases=["dbtest"]}).Databases[0].Full.Bad is null);
Check("zero frequency disables just that backup type",View(normal,p with{LogMinutes=0}).Databases[0] is{Full.Bad:false,Log.Bad:null});
Check("disabled policy produces no signals",Signals(normal,p with{Enabled=false}).Count==0);
Check("changed endpoint cannot inherit enabled policy",Signals(normal,p with{Endpoint="old.invalid:1433"}).Count==0);
Check("changed endpoint exposes review requirement",View(normal,p with{Endpoint="old.invalid:1433",Version=1}) is{PolicyNeedsReview:true}&&View(normal,p with{Endpoint="old.invalid:1433"}).Databases[0].Monitored==false);
var clockWrong=Database(log:-300);
Check("future backup timestamp is unknown",View(Sample(a,clockWrong)).Databases[0].Log.State=="unknown");
var noFamily=Database(full:null);noFamily["family_guid"]=null;
Check("invisible database family cannot prove missing backup",View(Sample(a,noFamily)).Databases[0].Full.Bad is null);
var replacement=Database();replacement["diff_backup_type"]="D";
Check("regular full can be identified as differential coverage",View(Sample(a,replacement)).Databases[0].Differential is{Bad:false,BackupType:"D"});
Check("stale target yields unknown coverage",View(normal with{ObservedAt=now.AddMinutes(-5)}).Coverage.All(c=>c.Status!="ok"));
Check("disconnected target has no fabricated healthy databases",View(normal with{Connected=false}).Databases.Count==0);
Check("legacy Agent clearly reports absent queries",View(normal with{Queries=[]}).Coverage.All(c=>c.Status=="not_collected"));
foreach(var status in new[]{"permission_denied","truncated","query_timeout","payload_limited"})
 Check(status+" cannot establish backup coverage",View(normal with{Queries=normal.Queries.Select(q=>q.Name=="backup_inventory"?q with{Status=status}:q).ToList()}).Databases.Count==0);
var primary=Sample(a,Database(full:null,log:null,ag:true));var secondary=Sample(b,Database(ag:true));
Check("AG secondary backup prevents false primary missing alert",View(primary,peers:[primary,secondary]).Databases[0] is{CoverageComplete:true,Full.Bad:false,Full.SourceTargetId:"node-b"});
Check("missing AG replica cannot prove absent backup",View(primary).Databases[0].Full.State=="unknown");
Check("fresh backup is useful even without complete replica coverage",View(Sample(a,Database(ag:true))).Databases[0] is{CoverageComplete:false,Full.Bad:false});
Check("replica in another environment is not joined",View(primary,peers:[primary,secondary],expected:[a,b with{Environment="other"}]).Databases[0].Full.State=="unknown");
var duplicate=secondary with{Queries=secondary.Queries.Select(q=>q.Name=="identity"?Q("identity",Row(("server_name",a.Name))):q.Name=="backup_inventory"?Q("backup_inventory",Database(full:null,ag:true)):q).ToList()};
Check("duplicate instance cannot establish full replica coverage",!View(primary,peers:[primary,duplicate]).Databases[0].CoverageComplete);
var wrongFamily=Database(ag:true);wrongFamily["family_guid"]="different-family";
Check("different database family cannot contribute AG evidence",View(primary,peers:[primary,Sample(b,wrongFamily)]).Databases[0].Full.Bad is null);
Check("all covered AG replicas missing backup can alert",View(primary,peers:[primary,Sample(b,Database(full:null,ag:true))]).Databases[0].Full.Bad==true);
Check("job failure and cancellation trigger",Signal(Sample(a,jobs:[Job(0)]),"backup_job_failed").Bad==true&&Signal(Sample(a,jobs:[Job(3)]),"backup_job_failed").Bad==true);
var upperJob=Job();upperJob["job_id"]=jobId.ToUpperInvariant();
Check("SQL GUID case is normalized for saved job selections",View(Sample(a,jobs:[upperJob])).Jobs[0]["job_id"]?.ToString()==jobId);
Check("job success is independent of actual backup age",Signal(Sample(a,Database(full:null),Job()),"backup_full").Bad==true&&Signal(normal,"backup_job_failed").Bad==false);
Check("selected disabled job alerts",Signal(Sample(a,jobs:[Job(enabled:false)]),"backup_job_disabled").Bad==true);
Check("deleted selected job alerts only with valid full inventory",Signal(Sample(a),"backup_job_disabled").Bad==true);
Check("job overrun alerts with running state",Signal(Sample(a,jobs:[Job(running:true,seconds:14401)]),"backup_job_slow").Bad==true);
Check("idle job cannot trigger duration alert",Signal(Sample(a,jobs:[Job(seconds:999999)]),"backup_job_slow").Bad==false);
var stopped=normal with{Queries=normal.Queries.Select(q=>q.Name=="backup_jobs"?Q("backup_jobs",Job(),Row(("row_kind","service"),("agent_running",false))):q).ToList()};
Check("SQL Agent stopped is independently detected",Signal(stopped,"backup_agent").Bad==true);
var running=normal with{Queries=normal.Queries.Select(q=>q.Name=="backup_running"?Q("backup_running",Row(("database_id",5),("database_name","DBTEST"),("total_elapsed_time",14401000))):q).ToList()};
Check("backup request duration triggers independently",Signal(running,"backup_slow").Bad==true);
Check("excluded running database neither triggers nor fabricates recovery",Signals(running,p with{ExcludedDatabases=["dbtest"]}).Single(s=>s.RuleId=="backup_slow").Bad is null);

var directory=Path.GetFullPath(Path.Combine(".local","backup-checks",Guid.NewGuid().ToString("N")));Directory.CreateDirectory(directory);
var settings=new PortalSettings(Path.Combine(directory,"metrics.db"),directory,"fixture","test","","",210000,[a,b]);
var protection=DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(directory,"keys")));var store=new AlertStore(settings,protection);
Check("policy saved with server endpoint and incremented version",store.SaveBackupPolicy(p with{Endpoint="forged"},"fixture") is{Version:1,Endpoint:"a.invalid:1433"});
try{store.SaveBackupPolicy(p,"fixture");throw new Exception("Expected version conflict");}catch(AccessConflictException){Check("concurrent policy overwrite rejected",true);}
var missing=Sample(a,Database(full:null));var two=missing with{Queries=missing.Queries.Select(q=>q.Name=="backup_inventory"?Q(q.Name,Database(full:null),Database(full:null,id:6,name:"OTHER")):q).ToList()};
store.Apply(Signals(two).Where(s=>s.RuleId=="backup_full").ToList(),now,false);
int IncidentCount(string extra=""){using var db=store.Open();using var cmd=db.CreateCommand();cmd.CommandText="SELECT COUNT(*) FROM incidents "+extra;return Convert.ToInt32(cmd.ExecuteScalar());}
Check("separate database alert scopes create two incidents",IncidentCount()==2);
store.Apply(Signals(two).Where(s=>s.RuleId=="backup_full").ToList(),now.AddSeconds(15),false);
Check("cached evidence never duplicates alerts",IncidentCount()==2);
now=now.AddSeconds(20);store.Apply(Signals(Sample(a)).Where(s=>s.RuleId=="backup_full").ToList(),now,false);
Check("one database recovery does not resolve another",IncidentCount("WHERE resolved_at IS NULL")==1);

Dictionary<string,object?> Run(int id,int status,string? job=null)=>Row(("row_kind","run"),("job_id",job??jobId),("job_name","Backup fixture"),("instance_id",id),("run_status",status),("run_date",20261110),("run_time",120000),("run_duration",15),("sql_message_id",status==0?3201:0),("command","NEVER_EXPOSE"));
var first=Sample(a,jobs:[Job(),Run(1,0)]);
Check("first import does not announce old historical failure",store.ImportBackupRuns(first,now).Count==0);
now=now.AddSeconds(20);var retried=Sample(a,jobs:[Job(),Run(3,1),Run(2,0),Run(1,0)]);var failures=store.ImportBackupRuns(retried,now);
Check("failure then success in same capture retains new failure",failures.SetEquals([jobId])&&Signals(retried,failures:failures).Single(s=>s.RuleId=="backup_job_failed").Bad==true);
Check("recovered job alert retains failed run message number",Signals(retried,failures:failures).Single(s=>s.RuleId=="backup_job_failed") is{Value:0,Detail:var detail}&&detail.Contains("3201"));
store=new AlertStore(settings,protection);
Check("restart retains pending same-capture failure",store.ImportBackupRuns(retried,now).SetEquals([jobId]));
now=now.AddSeconds(20);var next=Sample(a,jobs:[Job(),Run(3,1),Run(2,0)]);
Check("next independent successful observation can recover",store.ImportBackupRuns(next,now).Count==0&&Signal(next,"backup_job_failed").Bad==false);
for(var i=4;i<75;i++){now=now.AddMilliseconds(1);store.ImportBackupRuns(Sample(a,jobs:[Job(),Run(i,1,i%2==0?otherJob:jobId)]),now);}
var history=JsonSerializer.SerializeToElement(store.BackupRunHistory(a.Id,null,30,1));
Check("history filters selected job before counting and pagination",history.GetProperty("total").GetInt32()==38&&history.GetProperty("items").GetArrayLength()==38);
Check("unselected job has no records in selected history",JsonSerializer.SerializeToElement(store.BackupRunHistory(a.Id,otherJob,30,1)).GetProperty("total").GetInt32()==0);
Check("stored history never retains arbitrary job command",!history.ToString().Contains("NEVER_EXPOSE"));
using(var db=store.Open()){using var cmd=db.CreateCommand();cmd.CommandText="DELETE FROM backup_runs WHERE json_extract(config,'$.instance_id')=2";cmd.ExecuteNonQuery();}
now=now.AddSeconds(1);Check("purged older record cannot retrigger as a new failure",store.ImportBackupRuns(Sample(a,jobs:[Job(),Run(2,0)]),now).Count==0);
store.CleanupBackupRuns(now.AddDays(91));
Check("retention cleanup removes expired outcomes",JsonSerializer.SerializeToElement(store.BackupRunHistory(a.Id,null,90,1)).GetProperty("total").GetInt32()==0);

var clock=new ManualClock();var factory=new Factory();var collector=new SqlCollector(factory,clock);var sqlTarget=new SqlTarget{Id="test",Host="fixture.invalid"};
var sampled=await collector.Collect(sqlTarget,CancellationToken.None);
for(int i=0;i<3;i++){clock.Advance(15);await collector.Collect(sqlTarget,CancellationToken.None);}
Check("backup progress uses 15 second cadence",factory.Names.Count(n=>n=="backup_running")==4);
Check("backup state and history use 60 second cadence",new[]{"backup_inventory","backup_history","backup_jobs"}.All(n=>factory.Names.Count(x=>x==n)==1));
Check("extended snapshot fits existing receiver query count",sampled.Queries.Count==19);
var listener=await collector.Collect(sqlTarget with{Kind="listener"},CancellationToken.None);
Check("Listener never runs msdb backup checks",listener.Queries.All(q=>!q.Name.StartsWith("backup_")));
var bounded=BackupPayload.BoundQuery("backup_history",Enumerable.Range(0,101).Select(i=>Row(("backup_set_id",i))).ToList());
Check("history top-N limit does not invalidate successful state",bounded.Status=="ok"&&bounded.Rows.Count==100&&BackupEvaluation.True(bounded.Rows[0],"history_limited"));
Check("oversized database inventory is unknown, not complete",BackupPayload.BoundQuery("backup_inventory",Enumerable.Range(0,201).Select(i=>Database(id:i)).ToList()).Status=="truncated");
Check("oversized job history still permits latest job state",BackupPayload.BoundQuery("backup_jobs",[Job(),..Enumerable.Range(0,201).Select(i=>Run(i,1)),Row(("row_kind","service"),("agent_running",true))]) is{Status:"ok",Rows.Count:202});
Check("byte cap marks backup rows as incomplete",BackupPayload.BoundQuery("backup_jobs",[Row(("job_name",new string('x',200000)))]).Status=="truncated");
var large=normal with{Queries=[Q("performance_counters",Row(("cntr_value",42))),Q("backup_history",Row(("large",new string('x',Wire.MaxBatchBytes))))]};
var fitted=BackupPayload.Fit(new(1,Guid.NewGuid(),"fixture","live",now,[large]));
Check("batch cap protects existing performance metrics",JsonSerializer.SerializeToUtf8Bytes(fitted,Wire.Json).Length<=Wire.MaxBatchBytes&&fitted.Targets[0].Queries[0].Rows.Count==1&&fitted.Targets[0].Queries[1].Status=="payload_limited");

// Test legacy snapshot adapter and typed projection without loading SQL/evidence into the backup result.
using(var db=new SqliteConnection("Data Source="+settings.DatabasePath)){db.Open();using var cmd=db.CreateCommand();cmd.CommandText="CREATE TABLE batches(collector_id TEXT,mode TEXT,collected_at TEXT,received_at TEXT,payload TEXT); INSERT INTO batches VALUES('fixture','live',$at,$at,$payload)";cmd.Parameters.AddWithValue("$at",now.ToString("O"));cmd.Parameters.AddWithValue("$payload",JsonSerializer.Serialize(new SampleBatch(1,Guid.NewGuid(),"fixture","live",now,[normal with{Queries=[..normal.Queries,Q("session_context",Row(("sql_text","NEVER_EXPOSE")))]}]),Wire.Json));cmd.ExecuteNonQuery();}
var read=await new SnapshotStore(settings).BackupBatch(CancellationToken.None);
Check("backup snapshot excludes unrelated SQL text",read?.Targets.Count==1&&!JsonSerializer.Serialize(read,Wire.Json).Contains("NEVER_EXPOSE"));
Check("tests keep notification channels disabled",store.Channels().All(c=>!c.Enabled));
File.WriteAllText(Path.Combine(directory,"report.json"),JsonSerializer.Serialize(new{checks,realSqlQueries=0,externalMessages=0}));
Console.WriteLine($"{checks.Count} backup checks passed; report: {directory}");

sealed class ManualClock:TimeProvider
{
    DateTimeOffset current=DateTimeOffset.UtcNow;long tick;
    public override DateTimeOffset GetUtcNow()=>current;
    public override long GetTimestamp()=>tick;
    public override long TimestampFrequency=>TimeSpan.TicksPerSecond;
    public void Advance(int seconds){current=current.AddSeconds(seconds);tick+=TimeSpan.FromSeconds(seconds).Ticks;}
}
sealed class Factory:ISqlQuerySessionFactory
{
    public List<string> Names=[];
    public Task<ISqlQuerySession> Open(SqlTarget target,CancellationToken cancellation)=>Task.FromResult<ISqlQuerySession>(new Session(this));
    sealed class Session(Factory owner):ISqlQuerySession
    {
        public Task<QueryResult> Execute(string name,string sql,CancellationToken cancellation){owner.Names.Add(name);return Task.FromResult(new QueryResult(name,"ok",null,name=="identity"?[new(){["server_name"]="fixture"}]:name=="instances"?[new(){["sqlserver_start_time"]="boot"}]:[]));}
        public ValueTask DisposeAsync()=>ValueTask.CompletedTask;
    }
}
