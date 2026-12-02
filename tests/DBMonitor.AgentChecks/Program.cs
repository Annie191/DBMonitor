using System.Net;
using System.Text.Json;
using DBMonitor.Agent;
using DBMonitor.Contracts;
using Microsoft.Extensions.Logging.Abstractions;

var root=Path.GetFullPath(Path.Combine(".local","agent-checks",Guid.NewGuid().ToString("N")));
int checks=0;
void Check(string name,bool value){if(!value)throw new Exception(name);checks++;Console.WriteLine("PASS "+name);}
async Task<(AgentRunner Runner,Receiver Receiver,string Spool,List<SampleBatch> Old)> Setup(string name,int count)
{
    var dir=Path.Combine(root,name);var spool=Path.Combine(dir,"spool");Directory.CreateDirectory(spool);
    var old=new List<SampleBatch>();
    for(int i=0;i<count;i++)
    {
        var time=DateTimeOffset.UtcNow.AddHours(-10).AddMinutes(i);
        var batch=new SampleBatch(1,Guid.NewGuid(),"test-agent","live",time,[]);old.Add(batch);
        await File.WriteAllTextAsync(Path.Combine(spool,$"{time:yyyyMMddHHmmssfffffff}-{batch.BatchId}.json"),JsonSerializer.Serialize(batch,Wire.Json));
    }
    var options=new AgentOptions{CollectorId="test-agent",ReceiverUrl="https://receiver.test",DataDirectory=dir};
    var receiver=new Receiver();var http=new HttpClient(receiver);var log=new DiagnosticLog(Path.Combine(dir,"logs"),"agent");
    return(new AgentRunner(options,http,new SqlCollector(),NullLogger<AgentRunner>.Instance,log,new EnrollmentClient(options,http,log)),receiver,spool,old);
}
var backlog=await Setup("backlog",25);
Check("fresh sample delivered on first recovered cycle with 25 older batches",await backlog.Runner.RunOnce(true,CancellationToken.None));
Check("first upload is newly collected sample",backlog.Receiver.Sent[0].Mode=="self-test"&&backlog.Receiver.Sent[0].CollectedAt>DateTimeOffset.UtcNow.AddMinutes(-1));
Check("replay stays bounded at ten uploads",backlog.Receiver.Sent.Count==10);
Check("oldest nine historical batch IDs replay in order",backlog.Receiver.Sent.Skip(1).Select(b=>b.BatchId).SequenceEqual(backlog.Old.Take(9).Select(b=>b.BatchId)));
Check("unacknowledged history remains on disk",Directory.GetFiles(backlog.Spool,"*.json").Length==16);
Check("next live cycle bypasses remaining backlog",await backlog.Runner.RunOnce(true,CancellationToken.None)&&backlog.Receiver.Sent[10].Mode=="self-test");
Check("subsequent replay preserves remaining batch IDs",backlog.Receiver.Sent.Skip(11).Select(b=>b.BatchId).SequenceEqual(backlog.Old.Skip(9).Take(9).Select(b=>b.BatchId)));

var offline=await Setup("offline",12);offline.Receiver.Status=HttpStatusCode.ServiceUnavailable;
Check("offline response does not report success",!await offline.Runner.RunOnce(true,CancellationToken.None));
Check("offline cycle retains current and historical batches",Directory.GetFiles(offline.Spool,"*.json").Length==13&&offline.Receiver.Sent.Count==1);
offline.Receiver.Status=HttpStatusCode.OK;
Check("first recovery cycle delivers new sample without draining old queue first",await offline.Runner.RunOnce(true,CancellationToken.None));
Check("retry IDs retained for existing history",offline.Receiver.Sent.Skip(2).Select(b=>b.BatchId).SequenceEqual(offline.Old.Take(9).Select(b=>b.BatchId)));

var wrong=await Setup("wrong-ack",2);wrong.Receiver.WrongAck=true;
Check("mismatched acknowledgement keeps all batches",!await wrong.Runner.RunOnce(true,CancellationToken.None)&&Directory.GetFiles(wrong.Spool,"*.json").Length==3);
var duplicate=await Setup("duplicate-ack",1);duplicate.Receiver.Duplicate=true;
Check("durable duplicate acknowledgements clear matching queued files",await duplicate.Runner.RunOnce(true,CancellationToken.None)&&Directory.GetFiles(duplicate.Spool,"*.json").Length==0);
var poison=await Setup("malformed-history",1);await File.WriteAllTextAsync(Path.Combine(poison.Spool,"000-invalid.json"),"{");
Check("malformed old batch cannot block live sample",await poison.Runner.RunOnce(true,CancellationToken.None));
Check("malformed historical file retained for inspection",File.Exists(Path.Combine(poison.Spool,"000-invalid.json"))&&Directory.GetFiles(poison.Spool,"*.json").Length==2);
Console.WriteLine($"{checks} agent queue checks passed.");

foreach(var explicitlyPaused in new[]{true,false})
{
    var dir=Path.Combine(root,explicitlyPaused?"license-paused":"license-deadline");Directory.CreateDirectory(dir);
    var assignment=new AgentAssignment(1,true,60,[new(){Id="test",Host="must-not-query.invalid"}],new("expired",!explicitlyPaused,"License expired",DateTimeOffset.UtcNow.AddMinutes(-1),2));
    var fake=new LicenseReceiver(assignment);using var http=new HttpClient(fake);
    var options=new AgentOptions{CollectorId="test-agent",ReceiverUrl="https://receiver.test",DataDirectory=dir,ManagedConfiguration=true};
    var log=new DiagnosticLog(Path.Combine(dir,"logs"),"agent");
    var runner=new AgentRunner(options,http,new SqlCollector(),NullLogger<AgentRunner>.Instance,log,new EnrollmentClient(options,http,log));
    Check(explicitlyPaused?"license pause prevents SQL sampling and batch creation":"cached commercial deadline prevents continued sampling",await runner.RunOnce(false,CancellationToken.None)&&fake.Batches==0&&Directory.GetFiles(Path.Combine(dir,"spool"),"*.json").Length==0);
    Check("license pause preserves heartbeat channel",fake.Heartbeats==1);
}
Console.WriteLine($"{checks} total agent checks passed.");

foreach(var samplingVersion in new[]{0,1})
{
    var dir=Path.Combine(root,"sampling-"+samplingVersion);Directory.CreateDirectory(dir);
    var assignment=new AgentAssignment(1,true,60,[],SamplingVersion:samplingVersion);
    var fake=new LicenseReceiver(assignment);using var http=new HttpClient(fake);
    var options=new AgentOptions{CollectorId="test-agent",ReceiverUrl="https://receiver.test",DataDirectory=dir,ManagedConfiguration=true};
    var log=new DiagnosticLog(Path.Combine(dir,"logs"),"agent");
    var runner=new AgentRunner(options,http,new SqlCollector(),NullLogger<AgentRunner>.Instance,log,new EnrollmentClient(options,http,log));
    await runner.RunOnce(false,CancellationToken.None);
    Check(samplingVersion==0?"old managed server keeps full 60-second schedule":"new managed server enables 15-second schedule",runner.Layered==(samplingVersion==1)&&runner.IntervalSeconds==(samplingVersion==1?15:60));
    Check("heartbeat only advertises negotiated sampling",(fake.Heartbeat?.Sampling is not null)==(samplingVersion==1));
}
Console.WriteLine($"{checks} total agent checks passed with compatibility.");

async Task<(AgentRunner Runner,AgentAssignment Cached,RecordingCollector Collector,AssignmentReceiver Receiver,bool CacheUnchanged)> SyncCached(string name,AgentAssignment cached,AgentAssignment next)
{
    var dir=Path.Combine(root,"assignment-"+name);Directory.CreateDirectory(dir);
    var path=Path.Combine(dir,"assignment.json");
    var original=JsonSerializer.Serialize(cached,new JsonSerializerOptions(Wire.Json){WriteIndented=true});
    await File.WriteAllTextAsync(path,original);
    var receiver=new AssignmentReceiver(next);using var http=new HttpClient(receiver);
    var collector=new RecordingCollector();
    var options=new AgentOptions{CollectorId="test-agent",ReceiverUrl="https://receiver.test",DataDirectory=dir,ManagedConfiguration=true};
    var log=new DiagnosticLog(Path.Combine(dir,"logs"),"agent");
    var runner=new AgentRunner(options,http,collector,NullLogger<AgentRunner>.Instance,log,new EnrollmentClient(options,http,log));
    if(!await runner.RunOnce(false,CancellationToken.None))throw new Exception("Synthetic assignment cycle failed: "+name);
    var saved=await File.ReadAllTextAsync(path);
    return(runner,JsonSerializer.Deserialize<AgentAssignment>(saved,Wire.Json)!,collector,receiver,saved==original);
}
var sqlTarget=new SqlTarget{Id="sql",Host="sql.example.test"};
var mysqlTarget=new SqlTarget{Id="mysql",Host="mysql.example.test",Port=3306,Database="information_schema",DatabaseType="mysql",CredentialRef="mysql-monitor"};
var mixedAssignment=new AgentAssignment(10,true,60,[sqlTarget,mysqlTarget],SamplingVersion:1,DatabaseLogVersion:1);
var filtered=await SyncCached("capability-filter",mixedAssignment,mixedAssignment with{Targets=[sqlTarget]});
Check("same-revision capability filtering replaces cached MySQL targets",filtered.Cached.Revision==10&&filtered.Cached.Targets.SequenceEqual(new[]{sqlTarget}));
Check("filtered MySQL target is never collected",filtered.Collector.Collected.SequenceEqual(new[]{sqlTarget}));
Check("filtered MySQL target is absent from uploaded batches",filtered.Receiver.Sent.Single().Targets.Select(t=>t.Id).SequenceEqual(new[]{"sql"}));
var expanded=await SyncCached("capability-expand",mixedAssignment with{Targets=[sqlTarget]},mixedAssignment);
Check("same-revision capability expansion adds MySQL to cache and collection",expanded.Cached.Targets.SequenceEqual(mixedAssignment.Targets)&&expanded.Collector.Collected.Contains(mysqlTarget));
var disabled=await SyncCached("disabled",mixedAssignment,mixedAssignment with{Enabled=false});
Check("same-revision disabled assignment updates cache and stops collection",!disabled.Cached.Enabled&&disabled.Collector.Collected.Count==0&&disabled.Receiver.Sent.Count==0&&disabled.Runner.DatabaseLogTargets().Count==0);
var interval=await SyncCached("interval",mixedAssignment,mixedAssignment with{IntervalSeconds=120});
Check("same-revision interval change updates cache and active sampling",interval.Cached.IntervalSeconds==120&&interval.Runner.Sampling.StateSeconds==120&&interval.Collector.Sampling.All(s=>s.StateSeconds==120));
var rotated=mysqlTarget with{CredentialRef="mysql-monitor-rotated"};
var credential=await SyncCached("credential-reference",mixedAssignment,mixedAssignment with{Targets=[sqlTarget,rotated]});
Check("same-revision credential reference is applied to collection",credential.Cached.Targets[1]==rotated&&credential.Collector.Collected.Contains(rotated)&&!credential.Collector.Collected.Contains(mysqlTarget));
var changedEndpoint=sqlTarget with{Host="new-sql.example.test",Port=1444};
var endpoint=await SyncCached("endpoint",mixedAssignment,mixedAssignment with{Targets=[changedEndpoint,mysqlTarget]});
Check("same-revision endpoint change reaches collector and log assignments",endpoint.Cached.Targets[0]==changedEndpoint&&endpoint.Collector.Collected.Contains(changedEndpoint)&&endpoint.Runner.DatabaseLogTargets().Single()==changedEndpoint);
var equivalent=await SyncCached("equivalent",mixedAssignment,mixedAssignment with{Targets=[sqlTarget with{},mysqlTarget with{}]});
Check("equivalent deserialized target values do not rewrite cache",equivalent.CacheUnchanged&&equivalent.Collector.Collected.Count==2);
Console.WriteLine($"{checks} total agent checks passed with assignment synchronization.");

async Task ReplayPreparationChecks()
{
    var dir=Path.Combine(root,"rollback-preparation");Directory.CreateDirectory(Path.Combine(dir,"spool"));
    var sqlOnly=mixedAssignment with{Targets=[sqlTarget]};
    await File.WriteAllTextAsync(Path.Combine(dir,"assignment.json"),JsonSerializer.Serialize(sqlOnly,Wire.Json));
    var receiver=new AssignmentReceiver(sqlOnly);using var http=new HttpClient(receiver);
    var collector=new RecordingCollector();var options=new AgentOptions{CollectorId="test-agent",ReceiverUrl="https://receiver.test",DataDirectory=dir,ManagedConfiguration=true};
    var log=new DiagnosticLog(Path.Combine(dir,"logs"),"agent");
    var runner=new AgentRunner(options,http,collector,NullLogger<AgentRunner>.Instance,log,new EnrollmentClient(options,http,log));
    var ids=new List<Guid>();
    for(var i=0;i<12;i++)
    {
        var at=DateTimeOffset.UtcNow;var id=Guid.NewGuid();ids.Add(id);
        var pending=new SampleBatch(1,id,"test-agent","live",at,[new("sql","sql.example.test:1433","instance",true,at,1,null,[])]);
        await File.WriteAllTextAsync(Path.Combine(dir,"spool",$"{i:00}.json"),JsonSerializer.Serialize(pending,Wire.Json));
    }
    Check("rollback drain stays bounded and reports remaining history",!await runner.RunOnce(false,CancellationToken.None,replayOnly:true)&&receiver.Sent.Count==10&&Directory.GetFiles(Path.Combine(dir,"spool")).Length==2);
    Check("rollback drain never queries databases or creates a fresh batch",collector.Collected.Count==0&&receiver.Sent.All(b=>ids.Contains(b.BatchId)));
    Check("next drain clears remaining IDs after matching ACKs",await runner.RunOnce(false,CancellationToken.None,replayOnly:true)&&receiver.Sent.Select(b=>b.BatchId).SequenceEqual(ids));
    foreach(var invalid in new[]{"offline","mixed","wrong-ack","expired"})
    {
        var scenario=Path.Combine(root,"rollback-"+invalid);Directory.CreateDirectory(Path.Combine(scenario,"spool"));
        await File.WriteAllTextAsync(Path.Combine(scenario,"assignment.json"),JsonSerializer.Serialize(sqlOnly,Wire.Json));
        var assignment=invalid=="mixed"?mixedAssignment:invalid=="expired"?sqlOnly with{License=new("expired",false,"expired",DateTimeOffset.UtcNow.AddDays(-1),2)}:sqlOnly;
        var fake=new AssignmentReceiver(assignment){ConfigUnavailable=invalid=="offline",WrongAck=invalid=="wrong-ack"};using var client=new HttpClient(fake);
        var scenarioOptions=options with{DataDirectory=scenario};var recording=new RecordingCollector();var diagnostics=new DiagnosticLog(Path.Combine(scenario,"logs"),"agent");
        var scenarioRunner=new AgentRunner(scenarioOptions,client,recording,NullLogger<AgentRunner>.Instance,diagnostics,new EnrollmentClient(scenarioOptions,client,diagnostics));
        var file=Path.Combine(scenario,"spool","history.json");var original=JsonSerializer.SerializeToUtf8Bytes(new SampleBatch(1,Guid.NewGuid(),"test-agent","live",DateTimeOffset.UtcNow,[new("sql","sql.example.test:1433","instance",true,DateTimeOffset.UtcNow,1,null,[])]),Wire.Json);
        if(invalid!="offline")await File.WriteAllBytesAsync(file,original);
        if(invalid=="expired")File.SetLastWriteTimeUtc(file,DateTime.UtcNow.AddDays(-2));
        Check(invalid+" cannot report successful rollback preparation",!await scenarioRunner.RunOnce(false,CancellationToken.None,replayOnly:true)&&recording.Collected.Count==0);
        Check(invalid+" preserves queue and never fabricates a fresh batch",invalid=="offline"?fake.Sent.Count==0:File.ReadAllBytes(file).SequenceEqual(original));
    }
}
await ReplayPreparationChecks();
Console.WriteLine($"{checks} total Agent checks including rollback preparation passed.");

sealed class RecordingCollector : IDatabaseCollector
{
    public string DatabaseType=>"test";
    public List<SqlTarget> Collected {get;}=[];
    public List<SamplingIntervals> Sampling {get;}=[];
    public void RetainTargets(IEnumerable<SqlTarget> targets) { }
    public Task<TargetSnapshot> Collect(SqlTarget target,CancellationToken cancellation,SamplingIntervals? sampling=null,bool layered=true)
    {
        cancellation.ThrowIfCancellationRequested();Collected.Add(target);Sampling.Add(sampling??new());
        return Task.FromResult(new TargetSnapshot(target.Id,$"{target.Host}:{target.Port}",target.Kind,true,DateTimeOffset.UtcNow,1,null,[],Sampling:sampling,DatabaseType:target.DatabaseType));
    }
}
sealed class AssignmentReceiver(AgentAssignment assignment) : HttpMessageHandler
{
    public List<SampleBatch> Sent {get;}=[];
    public bool ConfigUnavailable {get;init;}
    public bool WrongAck {get;init;}
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellation)
    {
        object body=Array.Empty<Guid>();var path=request.RequestUri!.AbsolutePath;
        if(path.EndsWith("/config")){if(ConfigUnavailable)return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);body=assignment;}
        else if(path.EndsWith("/batches")){
            var batch=JsonSerializer.Deserialize<SampleBatch>(await request.Content!.ReadAsStringAsync(cancellation),Wire.Json)!;
            Sent.Add(batch);body=new BatchAcknowledgment(true,WrongAck?Guid.NewGuid():batch.BatchId,false,batch.Mode);
        }
        return new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(JsonSerializer.Serialize(body,Wire.Json))};
    }
}

sealed class LicenseReceiver(AgentAssignment assignment):HttpMessageHandler
{
    public int Batches,Heartbeats;
    public AgentHeartbeat? Heartbeat;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellation)
    {
        var path=request.RequestUri!.AbsolutePath;
        if(path.EndsWith("/batches"))Batches++;
        if(path.EndsWith("/heartbeat")){Heartbeats++;Heartbeat=JsonSerializer.Deserialize<AgentHeartbeat>(await request.Content!.ReadAsStringAsync(cancellation),Wire.Json);}
        var body=path.EndsWith("/config")?JsonSerializer.Serialize(assignment,Wire.Json):"[]";
        return new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(body)};
    }
}

sealed class Receiver:HttpMessageHandler
{
    public List<SampleBatch> Sent {get;}=[];
    public HttpStatusCode Status {get;set;}=HttpStatusCode.OK;
    public bool WrongAck {get;set;}
    public bool Duplicate {get;set;}
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellation)
    {
        var batch=JsonSerializer.Deserialize<SampleBatch>(await request.Content!.ReadAsStringAsync(cancellation),Wire.Json)!;Sent.Add(batch);
        var ack=new BatchAcknowledgment(true,WrongAck?Guid.NewGuid():batch.BatchId,Duplicate,batch.Mode);
        return new HttpResponseMessage(Status){Content=new StringContent(JsonSerializer.Serialize(ack,Wire.Json))};
    }
}
