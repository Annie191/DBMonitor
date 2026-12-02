using System.Text.Json;
using DBMonitor.Agent;
using DBMonitor.Contracts;
using DBMonitor.Infrastructure;
using DBMonitor.Portal;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;

var count=0;
void Check(string name,bool valid){if(!valid)throw new Exception(name);Console.WriteLine("PASS "+name);count++;}
void Reject(string name,Action action){try{action();throw new Exception("Expected rejection: "+name);}catch(ArgumentException){Check(name,true);}}
var now=DateTimeOffset.UtcNow;
var target=new SqlTarget{Id="mysql",Host="localhost",Port=23306,Database="information_schema",DatabaseType="mysql",CredentialRef="lab"};
target.Validate();
Check("old target JSON defaults to SQL Server",JsonSerializer.Deserialize<SqlTarget>("{\"id\":\"sql\",\"host\":\"sql\"}",Wire.Json)!.DatabaseType=="sqlserver");
Check("old snapshot JSON defaults to SQL Server",JsonSerializer.Deserialize<TargetSnapshot>("{\"id\":\"sql\",\"endpoint\":\"sql:1433\",\"kind\":\"instance\",\"queries\":[]}",Wire.Json)!.DatabaseType=="sqlserver");
Reject("credential reference rejects traversal",()=> (target with{CredentialRef="../password"}).Validate());
Reject("MySQL cannot disable certificate verification",()=> (target with{TrustServerCertificate=true}).Validate());
Reject("MySQL cannot masquerade as free Listener",()=> (target with{Kind="listener"}).Validate());
Check("supported versions scoped explicitly",MySqlCollector.VersionSupported("8.4.7")&&MySqlCollector.VersionSupported("8.0.44-commercial")&&!MySqlCollector.VersionSupported("10.11.2-MariaDB")&&!MySqlCollector.VersionSupported("8.0.21"));
Check("MySQL 8.x minimum is exactly 8.0.22",MySqlCollector.VersionSupported("8.0.22")&&!MySqlCollector.VersionSupported("8.0.21"));
Check("MySQL 9.x remains explicitly unsupported",!MySqlCollector.VersionSupported("9.0.0")&&!MySqlCollector.VersionSupported("9.6.1"));
var collector=new MySqlCollector(new FakeFactory());
var collected=await collector.Collect(target,CancellationToken.None);
Check("collector returns native engine and all five bounded query groups",collected.Connected&&collected.DatabaseType=="mysql"&&collected.Queries.Count==5);
Check("no credentials in snapshot",!JsonSerializer.Serialize(collected,Wire.Json).Contains("credential",StringComparison.OrdinalIgnoreCase));
Check("standalone is not a replication failure",MySqlMetrics.ReplicationThreadBad(collected)==false&&MySqlMetrics.ReplicationLagBad(collected,60)==false);
var failed=await new MySqlCollector(new FakeFactory(fail:true)).Collect(target,CancellationToken.None);
Check("connect failure returns bounded numeric error",!failed.Connected&&failed.ErrorNumber==-1&&failed.Queries.Count==0);
var canceled=new CancellationToken(true);try{await collector.Collect(target,canceled);throw new Exception("Cancellation swallowed");}catch(OperationCanceledException){Check("caller cancellation propagates",true);}
TargetSnapshot Sample(int offset,double queries=100,double uptime=1000,string uuid="uuid",string source="agent",string? io="Yes",string? sql="Yes",double? lag=0)=>new("mysql","localhost:23306","instance",true,now.AddSeconds(offset),1,null,
 [new("identity","ok",null,[new(){["server_uuid"]=uuid}]),new("mysql_status","ok",null,[new(){["Queries"]=queries,["Uptime"]=uptime,["Threads_connected"]=3}]),
 new("mysql_replication","ok",null,[new(){["Channel_Name"]="channel",["Replica_IO_Running"]=io,["Replica_SQL_Running"]=sql,["Seconds_Behind_Source"]=lag,["Last_IO_Errno"]=0,["Last_SQL_Errno"]=0}])],source,new(),"mysql");
var prior=Sample(0);var current=Sample(15,160,1015);
Check("QPS uses delta and actual interval",MySqlMetrics.Rate(current,prior,"Queries")==4);
Check("first sample has no rate",MySqlMetrics.Rate(current,null,"Queries") is null);
Check("restart invalidates rate",MySqlMetrics.Rate(Sample(15,160,10),prior,"Queries") is null);
Check("counter reset invalidates rate",MySqlMetrics.Rate(Sample(15,10,1015),prior,"Queries") is null);
Check("source switch invalidates rate",MySqlMetrics.Rate(current with{SourceCollectorId="backup"},prior,"Queries") is null);
Check("UUID change invalidates rate",MySqlMetrics.Rate(Sample(15,160,1015,"other"),prior,"Queries") is null);
Check("gap invalidates rate",MySqlMetrics.Rate(Sample(200,160,1200),prior,"Queries") is null);
Check("stopped applier with receiving thread running is unhealthy",MySqlMetrics.ReplicationThreadBad(Sample(0,sql:"No",lag:null))==true);
Check("NULL delay is unknown",MySqlMetrics.ReplicationLagBad(Sample(0,lag:null),60) is null);
Check("excess lag fires",MySqlMetrics.ReplicationLagBad(Sample(0,lag:61),60)==true);
var deniedReplication=current with{Queries=[new("mysql_replication","permission_denied",1227,[])]};
Check("permission failure cannot recover either replication rule",MySqlMetrics.ReplicationThreadBad(deniedReplication) is null&&MySqlMetrics.ReplicationLagBad(deniedReplication,60) is null);
Check("unknown thread field is not healthy",MySqlMetrics.ReplicationThreadBad(Sample(0,io:null)) is null&&MySqlMetrics.ReplicationLagBad(Sample(0,io:null),60) is null);
var staleReplication=current with{Queries=[new("mysql_replication","ok",null,[],now.AddMinutes(-10))]};
Check("old successful replication payload is stale for both rules",MySqlMetrics.ReplicationThreadBad(staleReplication) is null&&MySqlMetrics.ReplicationLagBad(staleReplication,60) is null);
Check("stopped thread invalidates even numeric lag",MySqlMetrics.ReplicationLagBad(Sample(0,sql:"No",lag:61),60) is null);
Check("delay threshold is strictly exceeded",MySqlMetrics.ReplicationLagBad(Sample(0,lag:60),60)==false);
var errored=Sample(0,lag:61);errored.Queries.Single(q=>q.Name=="mysql_replication").Rows[0]["Last_SQL_Errno"]=1062;
Check("replication errors trigger threads but invalidate lag",MySqlMetrics.ReplicationThreadBad(errored)==true&&MySqlMetrics.ReplicationLagBad(errored,60) is null);
var mixed=Sample(0,sql:"No",lag:null);var mixedQuery=mixed.Queries.Single(q=>q.Name=="mysql_replication");
mixedQuery.Rows[0]["Channel_Name"]="stopped";
mixed=mixed with{Queries=[mixedQuery with{Rows=[mixedQuery.Rows[0],Sample(0,lag:61).Queries.Single(q=>q.Name=="mysql_replication").Rows[0]]}]};
Check("another valid delayed channel still triggers lag",MySqlMetrics.ReplicationThreadBad(mixed)==true&&MySqlMetrics.ReplicationLagBad(mixed,60)==true);
var mixedHealthy=Sample(0);mixedHealthy=mixedHealthy with{Queries=[mixedQuery with{Rows=[mixedQuery.Rows[0],mixedHealthy.Queries.Single(q=>q.Name=="mysql_replication").Rows[0]]}]};
Check("healthy channel cannot hide another unknown lag",MySqlMetrics.ReplicationLagBad(mixedHealthy,60) is null);
var root=Path.GetFullPath(Path.Combine(".local","mysql-checks",Guid.NewGuid().ToString("N")));Directory.CreateDirectory(root);
var control=new ControlStore(Path.Combine(root,"control.db"));
control.SaveCollector(new("agent","Agent"),0,false,"test");
control.RecordEngineCapabilities("agent","sqlserver,mysql");
control.SaveTarget(new("mysql","MySQL","test","localhost",23306,"information_schema","instance",false,true,["agent"],"agent","mysql","lab"),control.Read().Revision,"test");
Check("legacy Agent gets no MySQL assignment",control.Assignment("agent",false).Targets.Count==0);
Check("capable Agent gets credential reference only",control.Assignment("agent",true).Targets.Single().CredentialRef=="lab");
Reject("existing target cannot change engines",()=>control.SaveTarget(control.Read().Targets.Single() with{DatabaseType="sqlserver",CredentialRef=null},control.Read().Revision,"test"));
var scoped=new AccessContext(new("user","reader","Reader","","active",false,null,1,[new("reader","target",["mysql"])],true),AccessCatalog.Defaults(),[new("mysql","MySQL","environment",true)]);
var sensitive=current with{Queries=[new("mysql_replication","ok",null,[new(){["Channel_Name"]="demo",["Replica_SQL_Running"]="Yes",["Source_Host"]="hidden-upstream",["Source_User"]="secret-user",["Source_Password"]="secret-password"}]),new("unreviewed_query","ok",null,[new(){["value"]="hidden"}])]};
var projected=JsonSerializer.Serialize(AccessProjection.Snapshot(new{batch=new SampleBatch(1,Guid.NewGuid(),"agent","live",now,[sensitive]),expectedTargets=new[]{new PortalTarget("mysql","MySQL","localhost:23306","instance","test","mysql")}},scoped),Wire.Json);
Check("MySQL projection exposes reviewed metrics only",projected.Contains("Replica_SQL_Running")&&!projected.Contains("hidden-upstream")&&!projected.Contains("secret-user")&&!projected.Contains("secret-password")&&!projected.Contains("unreviewed_query"));
var denied=scoped with{User=scoped.User with{Bindings=[]}};
Check("unauthorized target omitted including expected counts",!JsonSerializer.Serialize(AccessProjection.Snapshot(new{batch=new SampleBatch(1,Guid.NewGuid(),"agent","live",now,[sensitive]),expectedTargets=new[]{new PortalTarget("mysql","MySQL","localhost:23306","instance")}},denied),Wire.Json).Contains("localhost:23306"));
const string ownUuid="11111111-1111-4111-8111-111111111111",upstreamUuid="22222222-2222-4222-8222-222222222222";
var uuidTarget=current with{Queries=[
    new("identity","ok",null,[new(){["server_uuid"]=ownUuid,["server_name"]="authorized-mysql",["product_version"]="8.4.7"}]),
    new("mysql_replication","ok",null,[new(){["Channel_Name"]="demo",["Replica_IO_Running"]="Yes",["Replica_SQL_Running"]="Yes",["Seconds_Behind_Source"]=0,["Source_UUID"]=upstreamUuid,["Source_Host"]="private-upstream.example.test",["Source_Port"]=3306,["Retrieved_Gtid_Set"]=upstreamUuid+":1-20",["Executed_Gtid_Set"]=ownUuid+":1-10,"+upstreamUuid+":1-20"}])
]};
var uuidOther=current with{Id="mysql-other",Endpoint="private-upstream.example.test:3306",Queries=[new("identity","ok",null,[new(){["server_uuid"]=upstreamUuid,["server_name"]="private-upstream"}])]};
var uuidAccess=scoped with{Targets=[new("mysql","MySQL","environment",true),new("mysql-other","Private MySQL","private-environment",true)]};
JsonElement ProjectUuids(AccessContext access)=>JsonSerializer.SerializeToElement(AccessProjection.Snapshot(new{
    batch=new SampleBatch(1,Guid.NewGuid(),"agent","live",now,[uuidTarget,uuidOther]),
    expectedTargets=new[]{new PortalTarget("mysql","MySQL","localhost:23306","instance","test","mysql"),new PortalTarget("mysql-other","Private MySQL","private-upstream.example.test:3306","instance","private","mysql")}
},access),Wire.Json);
JsonElement UuidRow(JsonElement projection,string query)=>projection.GetProperty("batch").GetProperty("targets")[0].GetProperty("queries").EnumerateArray().Single(q=>q.GetProperty("name").GetString()==query).GetProperty("rows")[0];
bool UpstreamFieldsAbsent(JsonElement row)=>new[]{"Source_UUID","Source_Host","Source_Port","Retrieved_Gtid_Set","Executed_Gtid_Set"}.All(field=>!row.TryGetProperty(field,out _));
var uuidProjection=ProjectUuids(uuidAccess);
Check("scoped reader sees its authorized instance UUID without diagnostic permission",!uuidAccess.Allows("monitor.context.read","mysql")&&UuidRow(uuidProjection,"identity").GetProperty("server_uuid").GetString()==ownUuid);
Check("scoped reader cannot see upstream UUID endpoints or GTID fields",UpstreamFieldsAbsent(UuidRow(uuidProjection,"mysql_replication")));
Check("unauthorized instance and its UUID are removed from snapshot and expected targets",uuidProjection.GetProperty("batch").GetProperty("targets").GetArrayLength()==1&&uuidProjection.GetProperty("expectedTargets").GetArrayLength()==1&&!uuidProjection.GetRawText().Contains(upstreamUuid));
var uuidEnvironmentAccess=uuidAccess with{User=uuidAccess.User with{Bindings=[new("reader","environment",["environment"])]}};
var uuidEnvironmentProjection=ProjectUuids(uuidEnvironmentAccess);
Check("environment-scoped reader gets only local instance UUID",UuidRow(uuidEnvironmentProjection,"identity").GetProperty("server_uuid").GetString()==ownUuid&&!uuidEnvironmentProjection.GetRawText().Contains(upstreamUuid));
var uuidDbaAccess=uuidAccess with{User=uuidAccess.User with{Bindings=[new("dba","target",["mysql"])]}};
var uuidDbaProjection=ProjectUuids(uuidDbaAccess);
Check("scoped DBA diagnostic permission does not reveal upstream UUID or GTID",uuidDbaAccess.Allows("monitor.context.read","mysql")&&UuidRow(uuidDbaProjection,"identity").GetProperty("server_uuid").GetString()==ownUuid&&UpstreamFieldsAbsent(UuidRow(uuidDbaProjection,"mysql_replication")));
var uuidGlobalAccess=uuidAccess with{User=uuidAccess.User with{Bindings=[new("monitor-admin","all",[])]}};
var uuidGlobalProjection=ProjectUuids(uuidGlobalAccess);
Check("global monitor read retains local and upstream UUIDs without SQL diagnostic permission",uuidGlobalAccess.Allows("monitor.read")&&!uuidGlobalAccess.Allows("monitor.context.read","mysql")&&UuidRow(uuidGlobalProjection,"identity").GetProperty("server_uuid").GetString()==ownUuid&&UuidRow(uuidGlobalProjection,"mysql_replication").GetProperty("Source_UUID").GetString()==upstreamUuid&&uuidGlobalProjection.GetProperty("batch").GetProperty("targets").GetArrayLength()==2);
var uuidDeniedProjection=ProjectUuids(uuidAccess with{User=uuidAccess.User with{Bindings=[]}});
Check("reader with no monitor scope receives neither UUID nor target metadata",uuidDeniedProjection.GetProperty("batch").ValueKind==JsonValueKind.Null&&uuidDeniedProjection.GetProperty("expectedTargets").GetArrayLength()==0&&!uuidDeniedProjection.GetRawText().Contains(ownUuid)&&!uuidDeniedProjection.GetRawText().Contains(upstreamUuid));
Check("UUID projection leaves source data intact for later authorized readers",uuidTarget.Queries.Single(q=>q.Name=="identity").Rows[0]["server_uuid"]?.ToString()==ownUuid&&uuidTarget.Queries.Single(q=>q.Name=="mysql_replication").Rows[0]["Source_UUID"]?.ToString()==upstreamUuid);
var settings=new PortalSettings(Path.Combine(root,"batches.db"),root,"agent","admin","","",600000,[new("mysql","MySQL","localhost:23306","instance","test","mysql")]);
var engine=new AlertEngine(settings);var rules=AlertRule.Defaults();
var broken=Sample(0,sql:"No",lag:null);var badSignals=engine.Evaluate(new(1,Guid.NewGuid(),"agent","live",now,[broken]),null,rules);
Check("MySQL does not evaluate SQL Server rules",!badSignals.Any(s=>s.RuleId is "database" or "ag_replica" or "write_latency"));
Check("replication rule fires",badSignals.Single(s=>s.RuleId=="mysql_replication").Bad==true);
Check("stopped SQL thread with NULL delay leaves lag rule UNKNOWN",badSignals.Single(s=>s.RuleId=="mysql_replication_lag").Bad is null);
var retainedLagSignals=engine.Evaluate(new(1,Guid.NewGuid(),"agent","live",now,[Sample(0,sql:"No",lag:61)]),null,rules);
Check("stopped SQL thread with retained lag has unknown detail for both rules",retainedLagSignals.Where(s=>s.RuleId is "mysql_replication" or "mysql_replication_lag").All(s=>s.Detail.Contains("延迟=未知")&&!s.Detail.Contains("61")));
Check("retained lag detail does not change independent rule decisions",retainedLagSignals.Single(s=>s.RuleId=="mysql_replication").Bad==true&&retainedLagSignals.Single(s=>s.RuleId=="mysql_replication_lag").Bad is null);
var ioStoppedSignals=engine.Evaluate(new(1,Guid.NewGuid(),"agent","live",now,[Sample(0,io:"No",lag:61)]),null,rules);
Check("stopped IO thread invalidates lag in both rule details",ioStoppedSignals.Where(s=>s.RuleId is "mysql_replication" or "mysql_replication_lag").All(s=>s.Detail.Contains("延迟=未知")&&!s.Detail.Contains("61")));
var erroredSignals=engine.Evaluate(new(1,Guid.NewGuid(),"agent","live",now,[errored]),null,rules);
Check("replication error invalidates retained lag in both rule details",erroredSignals.Where(s=>s.RuleId is "mysql_replication" or "mysql_replication_lag").All(s=>s.Detail.Contains("延迟=未知")&&!s.Detail.Contains("61")));
foreach(var invalidLag in new object?[]{null,-1,double.NaN,double.PositiveInfinity,"not-a-number"}){
 var sample=Sample(0);var row=sample.Queries.Single(q=>q.Name=="mysql_replication").Rows[0];row["Seconds_Behind_Source"]=invalidLag;
 Check("invalid lag extraction and details agree: "+(invalidLag??"NULL"),MySqlMetrics.ObservedLag(row) is null&&engine.Evaluate(new(1,Guid.NewGuid(),"agent","live",now,[sample]),null,rules).Where(s=>s.RuleId is "mysql_replication" or "mysql_replication_lag").All(s=>s.Detail.Contains("延迟=未知")));
}
var unavailableSamples=new[]{Sample(-181,lag:61),Sample(0,lag:61) with{Connected=false},Sample(0,lag:61) with{Queries=[new("mysql_replication","ok",null,Sample(0,lag:61).Queries.Single(q=>q.Name=="mysql_replication").Rows,now.AddMinutes(-10))]}};
Check("stale disconnected or expired query details do not expose numeric lag",unavailableSamples.All(sample=>engine.Evaluate(new(1,Guid.NewGuid(),"agent","live",now,[sample]),null,rules).Where(s=>s.RuleId is "mysql_replication" or "mysql_replication_lag").All(s=>s.Bad is null&&s.Detail=="复制状态不可用。")));
var delayedSignals=engine.Evaluate(new(1,Guid.NewGuid(),"agent","live",now,[Sample(0,lag:61)]),null,rules);
Check("running threads with 61-second lag only trigger lag rule",delayedSignals.Single(s=>s.RuleId=="mysql_replication").Bad==false&&delayedSignals.Single(s=>s.RuleId=="mysql_replication_lag").Bad==true);
Check("valid lag remains numeric in both rule details",delayedSignals.Where(s=>s.RuleId is "mysql_replication" or "mysql_replication_lag").All(s=>s.Detail.Contains("延迟=61 秒")));
var mixedDetails=engine.Evaluate(new(1,Guid.NewGuid(),"agent","live",now,[mixed with{Queries=[mixedQuery with{Rows=[Sample(0,sql:"No",lag:61).Queries.Single(q=>q.Name=="mysql_replication").Rows[0],Sample(0,lag:62).Queries.Single(q=>q.Name=="mysql_replication").Rows[0]]}]}]),null,rules);
Check("multi-channel details preserve valid lag and hide invalid lag independently",mixedDetails.Where(s=>s.RuleId is "mysql_replication" or "mysql_replication_lag").All(s=>s.Detail.Contains("延迟=未知")&&s.Detail.Contains("延迟=62 秒")&&!s.Detail.Contains("61")));
var detailDirectory=Path.Combine(root,"lag-details");Directory.CreateDirectory(detailDirectory);
var detailStore=new AlertStore(settings with{StateDirectory=detailDirectory},DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(detailDirectory,"keys"))));
detailStore.Apply(retainedLagSignals,now,false);
using(var db=detailStore.Open()){
 var details=ControlStore.Rows(db,null,"SELECT detail FROM incidents WHERE rule_id='mysql_replication' UNION ALL SELECT detail FROM events WHERE kind='firing'");
 Check("persisted incident and trigger event retain unknown lag detail",details.Count==2&&details.All(row=>row["detail"] is string detail&&detail.Contains("延迟=未知")&&!detail.Contains("61")));
}
var unknownLagSignals=engine.Evaluate(new(1,Guid.NewGuid(),"agent","live",now,[Sample(0,lag:null)]),null,rules);
Check("running threads with NULL lag keep thread rule healthy and lag UNKNOWN",unknownLagSignals.Single(s=>s.RuleId=="mysql_replication").Bad==false&&unknownLagSignals.Single(s=>s.RuleId=="mysql_replication_lag").Bad is null);
var independentDirectory=Path.Combine(root,"independent-rules");Directory.CreateDirectory(independentDirectory);
var independentStore=new AlertStore(settings with{StateDirectory=independentDirectory},DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(independentDirectory,"keys"))));
void ApplyReplication(int offset,string sql="Yes",double? lag=0){var sample=Sample(offset,sql:sql,lag:lag);independentStore.Apply(engine.Evaluate(new(1,Guid.NewGuid(),"agent","live",sample.ObservedAt,[sample]),null,rules),sample.ObservedAt,false);}
int LagIncidents(bool activeOnly=false){using var db=independentStore.Open();return ControlStore.Rows(db,null,"SELECT id FROM incidents WHERE rule_id='mysql_replication_lag'"+(activeOnly?" AND resolved_at IS NULL":"")).Count;}
ApplyReplication(0,sql:"No",lag:null);ApplyReplication(15,sql:"No",lag:null);
using(var db=independentStore.Open())Check("two stopped-thread samples trigger only the thread incident",ControlStore.Rows(db,null,"SELECT id FROM incidents WHERE rule_id='mysql_replication' AND resolved_at IS NULL").Count==1&&ControlStore.Rows(db,null,"SELECT id FROM incidents WHERE rule_id='mysql_replication_lag'").Count==0);
ApplyReplication(30,lag:61);ApplyReplication(45,lag:null);ApplyReplication(60,lag:61);
Check("unknown delay interrupts the pending lag trigger streak",LagIncidents()==0);
ApplyReplication(75,lag:61);
Check("two independent valid high lags trigger the lag incident",LagIncidents(true)==1);
ApplyReplication(90,sql:"No",lag:null);
Check("stopped thread cannot resolve an existing lag incident",LagIncidents(true)==1);
ApplyReplication(105);ApplyReplication(120,lag:null);ApplyReplication(135);
Check("unknown delay interrupts the lag recovery streak",LagIncidents(true)==1);
ApplyReplication(150);
Check("two independent valid healthy lags resolve the lag incident",LagIncidents()==1&&LagIncidents(true)==0);
var store=new AlertStore(settings,DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(root,"keys"))));
store.Apply(badSignals,now,false);
store.Apply(engine.Evaluate(new(1,Guid.NewGuid(),"agent","live",now.AddSeconds(15),[current]),null,rules),now.AddSeconds(15),false);
using(var db=store.Open())Check("single healthy sample cannot recover two-sample rule",ControlStore.Rows(db,null,"SELECT id FROM incidents WHERE rule_id='mysql_replication' AND resolved_at IS NULL").Count==1);
var next=Sample(30,220,1030);
store.Apply(engine.Evaluate(new(1,Guid.NewGuid(),"agent","live",now.AddSeconds(30),[next]),null,rules),now.AddSeconds(30),false);
using(var db=store.Open())Check("two independent healthy samples recover",ControlStore.Rows(db,null,"SELECT id FROM incidents WHERE rule_id='mysql_replication' AND resolved_at IS NOT NULL").Count==1);
using(var db=new SqliteConnection("Data Source="+settings.DatabasePath)){
 db.Open();ControlStore.Run(db,null,"CREATE TABLE batches(collector_id TEXT,mode TEXT,collected_at TEXT,received_at TEXT,payload TEXT)");
 foreach(var sample in new[]{prior,current,next})ControlStore.Run(db,null,"INSERT INTO batches VALUES('agent','live',$time,$time,$payload)",("$time",sample.ObservedAt.ToString("O")),("$payload",JsonSerializer.Serialize(new SampleBatch(1,Guid.NewGuid(),"agent","live",sample.ObservedAt,[sample]),Wire.Json)));
}
var history=JsonSerializer.SerializeToElement(await new SnapshotStore(settings,new FixedClock(now.AddSeconds(31))).History("mysql",1,CancellationToken.None),Wire.Json);
Check("MySQL history exposes QPS without SQL Server metrics",history.GetProperty("points")[1].GetProperty("qps").GetDouble()==4&&history.GetProperty("points")[1].GetProperty("batchRate").ValueKind==JsonValueKind.Null);
Console.WriteLine($"{count} MySQL checks passed.");

sealed class FixedClock(DateTimeOffset now) : TimeProvider { public override DateTimeOffset GetUtcNow()=>now; }
sealed class FakeFactory(bool fail=false) : IMySqlQuerySessionFactory
{
 public Task<IMySqlQuerySession> Open(SqlTarget target,CancellationToken token){token.ThrowIfCancellationRequested();if(fail)throw new IOException("synthetic secret must not escape");return Task.FromResult<IMySqlQuerySession>(new FakeSession());}
}
sealed class FakeSession : IMySqlQuerySession
{
 public Task<QueryResult> Execute(string name,string sql,CancellationToken token){token.ThrowIfCancellationRequested();return Task.FromResult(new QueryResult(name,"ok",null,name=="identity"?[new(){["product_version"]="8.4.7"}]:[]));}
 public ValueTask DisposeAsync()=>ValueTask.CompletedTask;
}
