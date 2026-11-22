using DBMonitor.Contracts;
using DBMonitor.Infrastructure;
using DBMonitor.Portal;
using Microsoft.Data.Sqlite;
using Microsoft.AspNetCore.DataProtection;
using System.Text.Json;
var root=Path.GetFullPath(Path.Combine(".local","fleet-checks",Guid.NewGuid().ToString("N")));Directory.CreateDirectory(root);
int checks=0;void Check(string name,bool ok){if(!ok)throw new Exception(name);checks++;Console.WriteLine("PASS "+name);}
var control=new ControlStore(Path.Combine(root,"control.db"));
var first=control.SaveCollector(new("agent-a","A"),0,false,"test");var second=control.SaveCollector(new("agent-b","B"),1,false,"test");
var target=new ManagedTarget("node-a","Node A","env-a","a.test",1433,"master","instance",true,true,["agent-a","agent-b"],"agent-a");
control.SaveTarget(target,2,"test");control.SaveTarget(target with{Id="node-b",Name="Node B",Host="b.test"},3,"test");
Check("token scopes to collector",control.Authenticate("Bearer "+first.Token)?.Id=="agent-a"&&control.Authenticate("Bearer bad")==null);
Check("assignment includes only bound targets",control.Assignment("agent-a").Targets.Count==2);
try{control.SaveTarget(target,0,"test");throw new Exception("accepted stale revision");}catch(ArgumentException){Check("optimistic concurrency",true);}
try{control.SaveTarget(target with{Collectors=["missing"]},4,"test");throw new Exception("invalid binding");}catch(ArgumentException){Check("reject nonexistent collector",true);}
var rotated=control.SaveCollector(new("agent-a","A"),4,true,"test");Check("rotation revokes previous token",control.Authenticate("Bearer "+first.Token)==null&&control.Authenticate("Bearer "+rotated.Token)?.Id=="agent-a");
using(var c=control.Open()){var stored=(string)ControlStore.Rows(c,null,"SELECT hash FROM collector_tokens WHERE id='agent-a'")[0]["hash"]!;Check("only token hash persisted",stored==ControlStore.Hash(rotated.Token!)&&stored!=rotated.Token);}
var dbpath=Path.Combine(root,"samples.db");using var db=new SqliteConnection("Data Source="+dbpath);db.Open();ControlStore.Run(db,null,"CREATE TABLE batches(collector_id TEXT,batch_id TEXT,mode TEXT,collected_at TEXT,received_at TEXT,payload TEXT)");
var log=new DiagnosticLog(Path.Combine(root,"logs"),"receiver",central:e=>control.AddDiagnostics([e]));var canonical=new CanonicalStore(dbpath,control,log);canonical.Initialize("agent-a");
var start=DateTimeOffset.UtcNow.AddMinutes(-10);
TargetSnapshot Snap(string id,string host,int offset,bool connected=true,string source="agent-a")=>new(id,host+":1433","instance",connected,start.AddSeconds(offset),1,connected?null:53,[new("instances","ok",null,[new(){{"sqlserver_start_time","2026-10-01"}}]),new("performance_counters","ok",null,[new(){{"counter_name","Number of Deadlocks/sec"},{"instance_name","_Total"},{"cntr_type",272696576},{"cntr_value",offset}}])],source);
SampleBatch Batch(string source,int offset,TargetSnapshot? snap=null)=>new(1,Guid.NewGuid(),source,"live",start.AddSeconds(offset),[snap??Snap("node-a","a.test",offset,source:source)]);
void Accept(SampleBatch b,int offset){using var tx=db.BeginTransaction();canonical.Accept(db,tx,b,start.AddSeconds(offset));tx.Commit();}
long Count()=>Convert.ToInt64(ControlStore.Rows(db,null,"SELECT count(*) n FROM canonical_samples")[0]["n"]);
string Source()=>(string)ControlStore.Rows(db,null,"SELECT collector_id FROM selected_sources WHERE target_id='node-a'")[0]["collector_id"]!;
var original=Batch("agent-a",0);Accept(original,0);Accept(original,0);Check("duplicate batch does not duplicate canonical sample",Count()==1);
Accept(Batch("agent-b",1),1);Check("fresh preferred prevents duplicate backup count",Count()==1&&Source()=="agent-a");
Accept(Batch("agent-b",121),121);Check("backup takes over after preferred stale",Count()==2&&Source()=="agent-b");
Accept(Batch("agent-a",140),140);Check("preferred resumes without duplicate timestamp",Count()==3&&Source()=="agent-a");
Accept(Batch("agent-b",130),145);Check("late replay cannot roll back source time",Count()==3);
Accept(Batch("agent-b",160,Snap("node-a","wrong.test",160,source:"agent-b")),160);Check("endpoint mismatch cannot become source",Count()==3);
Accept(Batch("agent-b",181),181);Accept(Batch("agent-a",180,Snap("node-a","a.test",180,false)),182);Check("healthy backup wins over failed preferred",Source()=="agent-b");
Check("collector change breaks rate interval",AlertEngine.Deadlocks(Snap("node-a","a.test",240,source:"agent-b"),Snap("node-a","a.test",180)) is null);
Check("same source permits counter delta",AlertEngine.Deadlocks(Snap("node-a","a.test",240),Snap("node-a","a.test",180))==60);
var settings=new PortalSettings(dbpath,Path.Combine(root,"state"),"agent-a","admin","","",210000,[],Path.Combine(root,"control.db"));
Directory.CreateDirectory(settings.StateDirectory);
var store=new AlertStore(settings,DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(root,"keys"))));var engine=new AlertEngine(settings);
var sample=Batch("agent-a",250,Snap("node-a","a.test",250,false));var signals=engine.Evaluate(sample,null,store.Rules(),"node-a");Check("one target cannot advance another target conditions",signals.All(s=>s.TargetId=="node-a"));
store.Apply(signals,sample.CollectedAt,false,metadata:new(){["fleet_cursor"]="123"});store.Apply(signals,sample.CollectedAt,false,metadata:new(){["fleet_cursor"]="123"});
using(var c=store.Open()){var row=ControlStore.Rows(c,null,"SELECT config FROM conditions WHERE key='node-a/connection'")[0];Check("replayed sample doesn't double trigger",JsonDocument.Parse((string)row["config"]!).RootElement.GetProperty("badCount").GetInt32()==1&&store.Meta("fleet_cursor")=="123");}
var agentlog=new DiagnosticLog(Path.Combine(root,"agentlogs"),"agent","agent-a",true);agentlog.Emit("sql_query_failed","error","node-a",fields:[("query","databases"),("errorNumber",229),("password","DO-NOT-LOG")]);
var pending=agentlog.Pending();Check("diagnostic whitelist excludes secrets",pending.Length==1&&!JsonSerializer.Serialize(pending[0].Event).Contains("DO-NOT-LOG"));control.AddDiagnostics(pending.Select(p=>p.Event));control.AddDiagnostics(pending.Select(p=>p.Event));
using(var c=control.Open())Check("diagnostic retransmission is idempotent",Convert.ToInt64(ControlStore.Rows(c,null,"SELECT count(*) n FROM diagnostics WHERE component='agent'")[0]["n"])==1);
agentlog.Acknowledge(pending);Check("diagnostic acknowledgment clears spool",agentlog.Pending().Length==0);
var legacyPath=Path.Combine(root,"legacy.db");using(var old=new SqliteConnection("Data Source="+legacyPath)){old.Open();ControlStore.Run(old,null,"CREATE TABLE batches(collector_id TEXT,batch_id TEXT,mode TEXT,collected_at TEXT,received_at TEXT,payload TEXT)");foreach(var b in new[]{Batch("agent-a",1),Batch("agent-a",61)})ControlStore.Run(old,null,"INSERT INTO batches VALUES('agent-a',$id,'live',$time,$time,$payload)",("$id",b.BatchId.ToString()),("$time",b.CollectedAt.ToString("O")),("$payload",JsonSerializer.Serialize(b,Wire.Json)));}
new CanonicalStore(legacyPath,control,log).Initialize("agent-a");new CanonicalStore(legacyPath,control,log).Initialize("agent-a");
using(var old=new SqliteConnection("Data Source="+legacyPath)){old.Open();Check("streaming legacy import preserves history exactly once",Convert.ToInt64(ControlStore.Rows(old,null,"SELECT COUNT(*) n FROM canonical_samples")[0]["n"])==2);}
using(var old=new SqliteConnection("Data Source="+legacyPath)){old.Open();ControlStore.Run(old,null,"DELETE FROM fleet_meta WHERE key='legacy_imported:agent-a';UPDATE fleet_meta SET value=$time WHERE key='legacy_imported'",("$time",start.AddSeconds(70).ToString("O")));var late=Batch("agent-a",120);ControlStore.Run(old,null,"INSERT INTO batches VALUES('agent-a',$id,'live',$time,$time,$payload)",("$id",late.BatchId.ToString()),("$time",late.CollectedAt.ToString("O")),("$payload",JsonSerializer.Serialize(late,Wire.Json)));}
new CanonicalStore(legacyPath,control,log).Initialize("agent-a");using(var old=new SqliteConnection("Data Source="+legacyPath)){old.Open();Check("migration correction cannot import post-cutover backup samples",Convert.ToInt64(ControlStore.Rows(old,null,"SELECT COUNT(*) n FROM canonical_samples")[0]["n"])==2);}
Console.WriteLine($"{checks} fleet checks passed.");
