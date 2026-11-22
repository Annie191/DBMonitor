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
