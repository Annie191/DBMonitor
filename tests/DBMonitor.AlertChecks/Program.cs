using System.Text.Json;
using DBMonitor.Contracts;
using DBMonitor.Portal;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;

var path = Path.GetFullPath(Path.Combine(".local", "alert-checks", Guid.NewGuid().ToString("N")));
Directory.CreateDirectory(path);
var settings = new PortalSettings(Path.Combine(path,"source.db"), path, "test", "test", "", "", 210000, [new("node", "Test node", "localhost", "instance")]);
var protection = DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(path,"keys")));
var store = new AlertStore(settings, protection); var checks = new List<string>();
void Check(string name, bool condition) { if (!condition) throw new Exception("FAIL " + name); checks.Add(name); Console.WriteLine("PASS " + name); }
JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);
var now = DateTimeOffset.UtcNow;
JsonElement Search(string? status = null, string? severity = null, string? target = null, string? query = null) => Json(store.Search(now.AddDays(-30), now.AddMinutes(5), status, severity, target, null, query, 1));
int Count(string? status = null, string? severity = null, string? target = null, string? query = null) => Search(status, severity, target, query).GetProperty("total").GetInt32();
void Observe(string id, string rule, bool? bad, DateTimeOffset time, bool notify = true) => store.Apply([new(rule, id, "Test " + id, bad, bad == true ? 30 : 0, bad == true ? "Test condition" : "Test normal / unknown")], time, notify);
string SecretInDb()
{
    using var db = store.Open(); using var cmd = db.CreateCommand(); cmd.CommandText = "SELECT secret FROM channels WHERE id='email'"; return (string)cmd.ExecuteScalar()!;
}
Check("all configured rules and disabled channels", store.Rules().Count == AlertRule.Defaults().Count && store.Channels().All(c => !c.Enabled));
const string testSecret = "fake-smtp-secret-only-for-local-tests";
var email = new ChannelSettings { Id = "email", Enabled = true, Host = "smtp.example.test", From = "monitor@example.test", Username = "monitor", Secret = testSecret, Recipients = ["owner@example.test"] };
store.SaveChannel(email, "test-admin");
Check("SMTP credential encrypted in SQLite", !SecretInDb().Contains(testSecret) && store.Channels(true).Single(c => c.Id == "email").Secret == testSecret);
Check("channel read never returns credential", store.Channels().Single(c => c.Id == "email").Secret is null && store.Channels().Single(c => c.Id == "email").SecretSet);
store.SaveChannel(email with { Version = store.Channels().Single(c=>c.Id=="email").Version, Secret = "", Name = "Existing SMTP" }, "test-admin");
Check("empty credential retains saved secret", store.Channels(true).Single(c => c.Id == "email").Secret == testSecret);
Observe("node", "connection", true, now.AddSeconds(-120)); Check("single bad sample remains pending", Count() == 0);
Observe("node", "connection", true, now.AddSeconds(-60)); Check("second distinct sample triggers incident", Count("active") == 1);
var id = Search().GetProperty("items")[0].GetProperty("id").GetString()!;
Observe("node", "connection", true, now.AddSeconds(-60)); Observe("node", "connection", true, now.AddSeconds(-30));
Check("duplicate and repeated failure merge incident", Count() == 1 && Json(store.Detail(id)).GetProperty("events").GetArrayLength() == 1);
var fake = new FakeTransport(); var dispatch = new NotificationDispatcher(store, fake);
while (await dispatch.Once(CancellationToken.None)) { }
Check("one delivery for sustained incident", fake.Calls == 1);
store.Acknowledge(id,"operator"); store.Acknowledge(id,"operator");
Check("ack is idempotent and does not resolve fault", Count("active") == 1 && Json(store.Detail(id)).GetProperty("events").GetArrayLength() == 2);
Observe("node", "connection", false, now); Observe("node", "connection", null, now.AddSeconds(10)); Observe("node", "connection", false, now.AddSeconds(60));
Check("unknown data interrupts recovery streak", Count("active") == 1);
Observe("node", "connection", false, now.AddSeconds(120));
Check("two fresh normal samples resolve incident", Count("resolved") == 1 && Count("active") == 0);
while (await dispatch.Once(CancellationToken.None)) { }
Check("one recovery notification", fake.Calls == 2);
Observe("history", "blocking", true, now.AddDays(-2), false); Observe("history", "blocking", false, now.AddDays(-2).AddMinutes(1), false);
Check("backfill records recovered incident", Count("resolved") == 2 && Search(null,null,"history").GetProperty("items")[0].GetProperty("backfilled").GetInt32() == 1);
Check("backfill never enqueues messages", !await dispatch.Once(CancellationToken.None) && fake.Calls == 2);
Check("history filters match independent fields", Count("resolved","critical","node","connection") == 0 && Count("resolved","critical","node","Test") == 1 && Count(null,null,null,"' OR 1=1 --") == 0);
Observe("gap", "connection", true, now.AddMinutes(-10)); Observe("gap", "connection", true, now);
Check("sampling gap cannot complete old pending streak", Count("active",null,"gap") == 0);
store.Apply([],now,false,"cursor-proof","previous-proof"); Check("source cursor stored with lifecycle transaction", store.Meta("cursor") == "cursor-proof" && store.Meta("previous_batch") == "previous-proof");
var reopened = new AlertStore(settings, protection); Check("history and credential survive reopen", Json(reopened.Search(now.AddDays(-30),now.AddMinutes(5),null,null,null,null,null,1)).GetProperty("total").GetInt32() == 2 && reopened.Channels(true).First(c=>c.Id=="email").Secret == testSecret);
store.QueueTest("email", "operator"); var claimed = store.ClaimDelivery()!; store.RecoverInterruptedDeliveries();
Check("interrupted send becomes unknown without retry", Json(store.Deliveries(1)).GetProperty("items").EnumerateArray().Any(d=>d.GetProperty("id").GetString()==claimed.Id&&d.GetProperty("status").GetString()=="unknown") && store.ClaimDelivery() is null);
store.QueueTest("email","operator"); var retried = store.ClaimDelivery()!; store.CompleteDelivery(retried,new("retry","fake_429"));
Check("explicit temporary rejection schedules retry", Json(store.Deliveries(1)).GetProperty("items").EnumerateArray().Any(d=>d.GetProperty("id").GetString()==retried.Id&&d.GetProperty("status").GetString()=="queued"));
store.CompleteDelivery(retried with { Attempt = 3 },new("retry","fake_429")); // status already queued: cannot overwrite without a new claim.
using(var db=store.Open()) {using var cmd=db.CreateCommand();cmd.CommandText="UPDATE deliveries SET next_attempt='2000-01-01',attempts=2 WHERE id=$id";cmd.Parameters.AddWithValue("$id",retried.Id);cmd.ExecuteNonQuery();}
var third=store.ClaimDelivery()!;store.CompleteDelivery(third,new("retry","fake_429"));
Check("retry capped at three attempts", third.Attempt == 3 && store.ClaimDelivery() is null);
Observe("expired", "blocking", true, now.AddDays(-95), false); Observe("expired", "blocking", false, now.AddDays(-95).AddMinutes(1), false); Observe("old-active", "blocking", true, now.AddDays(-95), false);store.Cleanup(now);
using(var db=store.Open()){using var cmd=db.CreateCommand();cmd.CommandText="SELECT COUNT(*) FROM incidents WHERE target_id='expired'";Check("resolved alerts removed after ninety days",Convert.ToInt32(cmd.ExecuteScalar())==0);cmd.CommandText="SELECT COUNT(*) FROM incidents WHERE target_id='old-active' AND resolved_at IS NULL";Check("unresolved alerts retained beyond ninety days",Convert.ToInt32(cmd.ExecuteScalar())==1);}
Check("month query includes older still-active incidents",Count("active",null,"old-active")==1);
var before=store.Rules();bool rejected=false;try{store.SaveRules(before.Select(r=>r with {TriggerSamples=0}).ToList(),"test");}catch(ArgumentException){rejected=true;}Check("invalid rule thresholds rejected atomically",rejected&&store.Rules().All(r=>r.TriggerSamples>0));
QueryResult Q(string name,params Dictionary<string,object?>[] rows)=>new(name,"ok",null,rows);
TargetSnapshot T(DateTimeOffset time,string boot,long writes,long stall)=>new("node","local","instance",true,time,1,null,[Q("instances",new Dictionary<string,object?>(){["sqlserver_start_time"]=boot}),Q("file_io_counters",new Dictionary<string,object?>(){["database_id"]=1,["file_id"]=1,["num_of_writes"]=writes,["io_stall_write_ms"]=stall})]);
var t0=T(now.AddSeconds(-60),"a",10,20);var t1=T(now,"a",20,220);
Check("latency uses delta stalls divided by delta writes",AlertEngine.WriteLatency(t1,t0)==(true,20d));
Check("restart and counter reset invalidate latency",!AlertEngine.WriteLatency(t1,T(now.AddSeconds(-60),"b",1,1)).Valid&&!AlertEngine.WriteLatency(T(now,"a",2,10),t0).Valid);
Check("no writes is a valid interval without fabricated latency",AlertEngine.WriteLatency(T(now,"a",10,20),t0)==(true,null));
TargetSnapshot D(DateTimeOffset time,string boot,long count)=>T(time,boot,10,20) with { Queries = [Q("instances",new Dictionary<string,object?>(){["sqlserver_start_time"]=boot}),Q("performance_counters",new Dictionary<string,object?>(){["counter_name"]="Number of Deadlocks/sec",["instance_name"]="_Total",["cntr_type"]=272696576,["cntr_value"]=count})] };
Check("deadlocks use cumulative total delta",AlertEngine.Deadlocks(D(now,"a",9),D(now.AddSeconds(-60),"a",3))==6);
Check("deadlock counter restart reset gap and missing are unknown",AlertEngine.Deadlocks(D(now,"b",9),D(now.AddSeconds(-60),"a",3)) is null && AlertEngine.Deadlocks(D(now,"a",1),D(now.AddSeconds(-60),"a",3)) is null && AlertEngine.Deadlocks(D(now,"a",9),D(now.AddSeconds(-181),"a",3)) is null && AlertEngine.Deadlocks(t1,t0) is null);
Check("zero new deadlocks is a valid healthy interval",AlertEngine.Deadlocks(D(now,"a",3),D(now.AddSeconds(-60),"a",3))==0);
var engine=new AlertEngine(settings);var batch=new SampleBatch(1,Guid.NewGuid(),"test","live",now,[t1]);
var deadlockBatch=batch with {Targets=[D(now,"a",9)]};var priorDeadlockBatch=batch with {CollectedAt=now.AddSeconds(-60),Targets=[D(now.AddSeconds(-60),"a",3)]};
Check("deadlock signal fires from interval evidence",engine.Evaluate(deadlockBatch,priorDeadlockBatch,store.Rules()).Single(s=>s.RuleId=="deadlock") is {Bad:true,Value:6});
Check("missing deadlock data is unknown",engine.Evaluate(batch,null,store.Rules()).Single(s=>s.RuleId=="deadlock").Bad is null);
var pendingTarget=t1 with {Queries=[..t1.Queries,Q("io_pending",new Dictionary<string,object?>(){["pending_count"]=1,["oldest_pending_ms"]=15000})]};
Check("long I/O threshold measures pending duration",engine.Evaluate(batch with {Targets=[pendingTarget]},null,store.Rules()).Single(s=>s.RuleId=="long_io") is {Bad:true,Value:15000});
var read0=t0 with {Queries=[t0.Queries[0],Q("file_io_counters",new Dictionary<string,object?>(){["database_id"]=1,["file_id"]=1,["num_of_reads"]=20,["io_stall_read_ms"]=100})]};
var read1=t1 with {Queries=[t1.Queries[0],Q("file_io_counters",new Dictionary<string,object?>(){["database_id"]=1,["file_id"]=1,["num_of_reads"]=25,["io_stall_read_ms"]=350})]};
Check("read latency divides read stalls by read operations",AlertEngine.FileLatency(read1,read0,"read")== (true,50d));
Check("freshness checks stale targets independently",engine.Freshness(batch,now.AddSeconds(181),180).Single().Bad==true);
var gateway=new FakeGateway();using var transport=new NotificationTransport(gateway);
var sms=new ChannelSettings{Id="sms",GatewayUrl="https://sms.example.test/send",Secret="fake-gateway-token",SecretSet=true,Recipients=["+8613800000000"],Template="template-1"};
var message=new AlertMessage(Guid.NewGuid().ToString(),"incident","firing","critical","node","rule","detail",now);
Check("SMS gateway validates accepted response and stable id",(await transport.Send(sms,sms.Recipients[0],message,CancellationToken.None)).Status=="submitted"&&gateway.ValidRequest);
gateway.Response="{}";Check("HTTP success without acceptance is unknown",(await transport.Send(sms,sms.Recipients[0],message,CancellationToken.None)).Status=="unknown");
gateway.Code=System.Net.HttpStatusCode.TooManyRequests;Check("gateway rate limit is explicitly retryable",(await transport.Send(sms,sms.Recipients[0],message,CancellationToken.None)).Status=="retry");
gateway.Code=System.Net.HttpStatusCode.InternalServerError;Check("ambiguous gateway failure never auto-retries",(await transport.Send(sms,sms.Recipients[0],message,CancellationToken.None)).Status=="unknown");
Console.WriteLine($"{checks.Count} backend checks passed. External messages sent: 0.");
File.WriteAllText(Path.Combine(path,"report.json"),AlertJson.Write(new{checks,externalMessages=0}));

sealed class FakeTransport : INotificationTransport
{
    public int Calls {get;private set;}
    public Task<DeliveryResult> Send(ChannelSettings channel,string recipient,AlertMessage message,CancellationToken cancellation)
    {
        if(!recipient.EndsWith("@example.test",StringComparison.Ordinal))throw new InvalidOperationException("Only reserved test recipients permitted.");
        Calls++; return Task.FromResult(new DeliveryResult("submitted","fake_accepted",message.DeliveryId));
    }
}
sealed class FakeGateway : HttpMessageHandler
{
    public string Response="{\"accepted\":true,\"messageId\":\"fake-provider-id\"}";
    public System.Net.HttpStatusCode Code=System.Net.HttpStatusCode.OK;
    public bool ValidRequest;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)
    {
        using var json=JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
        ValidRequest=request.RequestUri!.Host=="sms.example.test"&&request.Headers.Authorization?.Parameter=="fake-gateway-token"&&request.Headers.GetValues("Idempotency-Key").Single()==json.RootElement.GetProperty("id").GetString()&&json.RootElement.GetProperty("recipient").GetString()=="+8613800000000";
        return new HttpResponseMessage(Code){Content=new StringContent(Response)};
    }
}
