using System.Text.Json;
using DBMonitor.Agent;
using DBMonitor.Contracts;
using DBMonitor.Infrastructure;
using DBMonitor.Portal;
using Microsoft.AspNetCore.DataProtection;

var passed=0;void Check(string name,bool valid){if(!valid)throw new Exception(name);Console.WriteLine("PASS "+name);passed++;}
var root=Path.GetFullPath(Path.Combine(".local","diagnosis-checks",Guid.NewGuid().ToString("N")));Directory.CreateDirectory(root);
var settings=new PortalSettings(Path.Combine(root,"samples.db"),root,"collector","admin","","",210000,[new("node","Node","node:1433","instance")]);
var store=new AlertStore(settings,DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(root,"keys"))));
var engine=new AlertEngine(settings);var now=DateTimeOffset.UtcNow.AddMinutes(-10);
Dictionary<string,object?> R(params (string,object?)[] items)=>items.ToDictionary(p=>p.Item1,p=>p.Item2);
TargetSnapshot Sample(DateTimeOffset at,int count,string boot="2026-11-01T00:00:00",string source="collector")=>new("node","node:1433","instance",true,at,1,null,[
    new("identity","ok",null,[R(("server_name","NODE"),("physical_host","NODE"))]),
    new("instances","ok",null,[R(("sqlserver_start_time",boot))]),
    new("performance_counters","ok",null,[R(("counter_name","Number of Deadlocks/sec"),("instance_name","_Total"),("cntr_type",272696576),("cntr_value",count))])],source);
SampleBatch Batch(TargetSnapshot t)=>new(1,Guid.NewGuid(),"collector","live",t.ObservedAt,[t]);
var prior=Sample(now,0);var current=Sample(now.AddSeconds(15),1);
var signal=engine.Evaluate(Batch(current),Batch(prior),store.Rules()).Single(s=>s.RuleId=="deadlock");
Check("positive counter interval includes real instance identity",signal.Bad==true&&signal.DeadlockWindow?.Start==now&&signal.DeadlockWindow.End==current.ObservedAt);
store.Apply([signal],current.ObservedAt,true,contextBatch:Batch(current));
var id=store.RecentIncidentIds().Single();
store.Apply([signal with{Bad=false,Value=0,Evidence=null,DeadlockWindow=null}],now.AddSeconds(30),true);
store.Apply([signal with{Bad=false,Value=0,Evidence=null,DeadlockWindow=null}],now.AddSeconds(45),true);
var before=JsonSerializer.Serialize(store.Detail(id));
int Notifications(){using var db=store.Open();using var cmd=db.CreateCommand();cmd.CommandText="SELECT COUNT(*) FROM deliveries";return Convert.ToInt32(cmd.ExecuteScalar());}
var notifications=Notifications();
DatabaseEvent Dead(DateTimeOffset at,string key)=>new(DatabaseEventPolicy.Hash(key),"system_health","xml_deadlock_report",at,"deadlock",Sessions:[new(){["process_id"]="process1",["session_id"]="51",["sql_text"]="UPDATE dbo.T SET v='private'",["login_name"]="domain\\test"}]);
var valid=Dead(now.AddSeconds(9.536),"late");var identity=DeadlockWindow.Identity(current)!;
store.SupplementDatabaseDeadlock("node",identity,"collector","node:1433",valid);
store.SupplementDatabaseDeadlock("node",identity,"collector","node:1433",valid);
Check("late pre-trigger event attaches after recovery once",store.Evidence(id).Count==1&&store.Incident(id)["resolved_at"] is string);
Check("supplementation cannot send notifications",Notifications()==notifications);
foreach(var testCase in new[]{("node",identity,"collector","node:1433",Dead(now,"exclusive-start")),("node",identity,"collector","node:1433",Dead(now.AddSeconds(15.001),"after")),("other",identity,"collector","node:1433",valid),("node",new string('A',64),"collector","node:1433",valid),("node",identity,"other","node:1433",valid),("node",identity,"collector","other:1433",valid)})
    store.SupplementDatabaseDeadlock(testCase.Item1,testCase.Item2,testCase.Item3,testCase.Item4,testCase.Item5);
Check("boundaries target boot collector endpoint cannot cross-associate",store.Evidence(id).Count==1);
store.SupplementDatabaseDeadlock("node",identity,"collector","node:1433",Dead(current.ObservedAt,"inclusive-end"));
Check("interval right boundary inclusive",store.Evidence(id).Count==2);
Check("restart source switch and invalid spacing do not create windows",DeadlockWindow.Create(Sample(current.ObservedAt,1,"2026-11-02T00:00:00"),prior)==null&&DeadlockWindow.Create(current with{SourceCollectorId="other"},prior)==null&&DeadlockWindow.Create(current with{ObservedAt=now.AddSeconds(181)},prior)==null);
// A legacy incident has no safe window until consecutive raw counters reconstruct it.
var later=now.AddMinutes(2);store.Apply([new("deadlock","node","Node",true,1,"legacy")],later.AddSeconds(15),false);
var legacy=store.RecentIncidentIds().First(i=>i!=id);var late=Dead(later.AddSeconds(10),"legacy-late");
store.SupplementDatabaseDeadlock("node",identity,"collector","node:1433",late);
Check("legacy interval is not guessed",store.Evidence(legacy).Count==0);
store.RebuildDeadlockWindows(legacy,[Sample(later,5),Sample(later.AddSeconds(15),6)]);
store.SupplementDatabaseDeadlock("node",identity,"collector","node:1433",late);
Check("legacy interval rebuilt from actual positive counter samples",store.Evidence(legacy).Count==1);
var dbEvents=new DatabaseEventStore(settings.DatabasePath);
var eventBatch=new DatabaseEventBatch(1,Guid.NewGuid(),"collector","node","node:1433",identity,DateTimeOffset.UtcNow,[valid with{Message="Error 833; password=secret;"}],[new("error_log","permission_denied",now,DateTimeOffset.UtcNow,"Permission unavailable",229)]);
Check("valid bounded database batch accepted",DatabaseEventPolicy.Valid(eventBatch,DateTimeOffset.UtcNow)&&!dbEvents.Accept(eventBatch,DateTimeOffset.UtcNow));
Check("retry acknowledged idempotently",dbEvents.Accept(eventBatch,DateTimeOffset.UtcNow));
dbEvents.Accept(eventBatch with{BatchId=Guid.NewGuid(),CollectorId="backup"},DateTimeOffset.UtcNow);
using(var db=dbEvents.Open()){using var cmd=db.CreateCommand();cmd.CommandText="SELECT COUNT(*) FROM database_events";Check("duplicate agents share one source event record",Convert.ToInt32(cmd.ExecuteScalar())==1);}
var saved=dbEvents.Events("node",now,DateTimeOffset.UtcNow);
Check("receiver sanitizes credentials and SQL literals",saved.All(e=>!e.Item.Event.Message.Contains("secret")&&!e.Item.Event.Sessions![0]["sql_text"].Contains("private")));
Check("source coverage persists permission failure",JsonSerializer.Serialize(dbEvents.Coverage("node",now,DateTimeOffset.UtcNow)).Contains("permission_denied"));
Check("unknown schema future event and excessive messages rejected",!DatabaseEventPolicy.Valid(eventBatch with{SchemaVersion=2},DateTimeOffset.UtcNow)&&!DatabaseEventPolicy.Valid(eventBatch with{Events=[valid with{EventTime=DateTimeOffset.UtcNow.AddDays(1)}]},DateTimeOffset.UtcNow)&&!DatabaseEventPolicy.Valid(eventBatch with{Events=[valid with{Message=new string('a',9000)}]},DateTimeOffset.UtcNow));
var xml=$"""
<event name="xml_deadlock_report" timestamp="{now:O}"><data name="xml_report"><value><deadlock><victim-list><victimProcess id="process1"/></victim-list><process-list><process id="process1" spid="51" hostname="client" loginname="domain\user"><executionStack><frame>unknown</frame></executionStack><inputbuf>UPDATE dbo.T SET v='private'</inputbuf></process></process-list><resource-list><keylock dbid="5" objectname="DBTEST.dbo.T"/></resource-list></deadlock></value></data></event>
""";
var parsed=DatabaseLogReader.ParseXel("file-offset",xml)!;
Check("XEL uses XML UTC time and SQL input buffer fallback",parsed.EventTime==now&&parsed.Sessions![0]["sql_text"].Contains("UPDATE")&&!parsed.Sessions[0]["sql_text"].Contains("private")&&parsed.Sessions[0]["is_victim"]=="true");
bool rejected=false;try{DatabaseLogReader.ParseXel("x","<!DOCTYPE event [<!ENTITY x SYSTEM 'file:///secret'>]><event>&x;</event>");}catch(System.Xml.XmlException){rejected=true;}
Check("XML external entities and DTD prohibited",rejected);
Check("oversize XML retains original time and explicit truncation",DatabaseLogReader.ParseXel("large",new string('x',262145),now) is {Truncated:true} big&&big.EventTime==now);
var huge=parsed with{Sessions=Enumerable.Range(0,20).Select(i=>new Dictionary<string,string>{["is_victim"]=i==19?"true":"false",["sql_text"]=new string('界',1024),["program_name"]=new string('界',512)}).ToList()};
var bounded=DatabaseLogReader.BoundEvent(huge);
Check("large Unicode deadlock bounded with truncation and victim retained",JsonSerializer.SerializeToUtf8Bytes(bounded,Wire.Json).Length<=64*1024&&bounded.Truncated&&bounded.Sessions!.First()["is_victim"]=="true");
var stateFile=Path.Combine(root,"checkpoint");DatabaseLogWorker.Atomic(stateFile,[1,2,3]);Check("durable atomic checkpoint roundtrip",File.ReadAllBytes(stateFile).SequenceEqual(new byte[]{1,2,3})&&!File.Exists(stateFile+".tmp"));
var oldAssignment=JsonSerializer.Deserialize<AgentAssignment>("{\"revision\":1,\"enabled\":true,\"intervalSeconds\":60,\"targets\":[]}",Wire.Json)!;
Check("old receiver never enables new log protocol implicitly",oldAssignment.DatabaseLogVersion==0);
Check("existing SQL permissions stay scoped and monitor administrator cannot read logs",!AccessCatalog.Defaults().Single(r=>r.Id=="monitor-admin").Permissions.Contains("monitor.context.read"));
dbEvents.Cleanup(DateTimeOffset.UtcNow.AddDays(31));Check("unassociated raw logs expire after 30 days",dbEvents.Events("node",now,DateTimeOffset.UtcNow).Count==0);
var fixture=Path.GetFullPath("tests/DBMonitor.DiagnosisChecks/fixtures/late-deadlock.json");
var realSamples=JsonSerializer.Deserialize<List<TargetSnapshot>>(File.ReadAllText(fixture),Wire.Json)!;
var realRoot=Path.Combine(root,"real-replay");Directory.CreateDirectory(realRoot);
var realSettings=settings with{StateDirectory=realRoot,Targets=[new(realSamples[0].Id,"Replay",realSamples[0].Endpoint,"instance")]};
var replay=new AlertStore(realSettings,DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(realRoot,"keys"))));
var replayEngine=new AlertEngine(realSettings);SampleBatch? previous=null;
foreach(var sample in realSamples){var batch=Batch(sample);replay.Apply(replayEngine.Evaluate(batch,previous,replay.Rules()).Where(s=>s.RuleId=="deadlock").ToList(),sample.ObservedAt,false,contextBatch:batch);previous=batch;}
using(var db=replay.Open()){
    using var cmd=db.CreateCommand();cmd.CommandText="SELECT id FROM incidents WHERE rule_id='deadlock' ORDER BY first_seen";
    using var reader=cmd.ExecuteReader();var realIds=new List<string>();while(reader.Read())realIds.Add(reader.GetString(0));
    Check("synthetic counter replay creates exactly two incidents",realIds.Count==2);
    Check("synthetic delayed event at 06:48:24 gains two SQL participants after 06:48:45 delivery",replay.Evidence(realIds[1]) is {Count:1} realEvidence&&realEvidence[0].Sessions.Count==2&&realEvidence[0].ObservedAt.ToUniversalTime().ToString("HH:mm:ss")=="06:48:24");
}
var queueRoot=Path.Combine(root,"agent-log-queue");Directory.CreateDirectory(queueRoot);
var agentOptions=new AgentOptions{CollectorId="queue-test",ReceiverUrl="https://fixture.invalid",DataDirectory=queueRoot,ManagedConfiguration=true};
var queueHttp=new LogQueueReceiver();using var http=new HttpClient(queueHttp);
var diagnosticLog=new DiagnosticLog(Path.Combine(queueRoot,"logs"),"agent");
var runner=new AgentRunner(agentOptions,http,new SqlCollector(),Microsoft.Extensions.Logging.Abstractions.NullLogger<AgentRunner>.Instance,diagnosticLog,new EnrollmentClient(agentOptions,http,diagnosticLog));
await runner.RunOnce(true,CancellationToken.None);
var fakeReader=new FakeLogReader();var worker=new DatabaseLogWorker(agentOptions,runner,http,diagnosticLog,fakeReader);
var spool=Path.Combine(queueRoot,"database-logs","spool");
await worker.RunOnce(CancellationToken.None);
Check("separate log queue stores events before upload",Directory.GetFiles(spool,"*.json").Length==1&&fakeReader.Calls==1);
queueHttp.Drop=true;await worker.RunOnce(CancellationToken.None);
Check("network outage never prevents new log reads and durable spooling",Directory.GetFiles(spool,"*.json").Length==2&&fakeReader.Calls==2);
queueHttp.Drop=false;queueHttp.Wrong=true;await worker.RunOnce(CancellationToken.None);
Check("wrong database ACK never deletes queued events",Directory.GetFiles(spool,"*.json").Length==3);
queueHttp.Wrong=false;await worker.RunOnce(CancellationToken.None);
Check("valid duplicate ACK drains old logs and retains new page",Directory.GetFiles(spool,"*.json").Length==1&&queueHttp.Acknowledged.Count==3);
Check("next log read resumes from durably saved checkpoint",fakeReader.HadCheckpoint);
File.WriteAllText(Path.Combine(spool,"000-malformed.json"),"{");await worker.RunOnce(CancellationToken.None);
Check("corrupt old log page is isolated without blocking collection",File.Exists(Path.Combine(spool,"000-malformed.json.invalid"))&&fakeReader.Calls==5);

Console.WriteLine($"{passed} diagnosis checks passed. External messages sent: 0.");

sealed class FakeLogReader:IDatabaseLogReader
{
    public int Calls;public bool HadCheckpoint;
    public Task<LogRead> Read(AgentOptions options,SqlTarget target,LogCheckpoint? checkpoint,CancellationToken cancel)
    {
        Calls++;HadCheckpoint|=checkpoint is not null;var now=DateTimeOffset.UtcNow;
        return Task.FromResult(new LogRead(new(1,Guid.NewGuid(),options.CollectorId,target.Id,$"{target.Host}:{target.Port}",new string('A',64),now,[],[new("error_log","ok",now.AddSeconds(-30),now,"fixture")]),new(new string('A',64),new(now),new(now))));
    }
}
sealed class LogQueueReceiver:HttpMessageHandler
{
    public bool Drop,Wrong;public List<Guid> Acknowledged=[];
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancel)
    {
        object body=new object[0];var path=request.RequestUri!.AbsolutePath;
        if(path.EndsWith("/config"))body=new AgentAssignment(1,true,60,[new(){Id="node",Host="node"}],SamplingVersion:1,DatabaseLogVersion:1);
        if(path.EndsWith("/batches")){var b=JsonSerializer.Deserialize<SampleBatch>(await request.Content!.ReadAsStringAsync(cancel),Wire.Json)!;body=new BatchAcknowledgment(true,b.BatchId,false,b.Mode);}
        if(path.EndsWith("/database-events")){
            if(Drop)throw new HttpRequestException("fixture outage");
            var b=JsonSerializer.Deserialize<DatabaseEventBatch>(await request.Content!.ReadAsStringAsync(cancel),Wire.Json)!;
            if(!Wrong)Acknowledged.Add(b.BatchId);body=new BatchAcknowledgment(true,Wrong?Guid.NewGuid():b.BatchId,true,"database-events");
        }
        return new HttpResponseMessage(System.Net.HttpStatusCode.OK){Content=new StringContent(JsonSerializer.Serialize(body,Wire.Json))};
    }
}
