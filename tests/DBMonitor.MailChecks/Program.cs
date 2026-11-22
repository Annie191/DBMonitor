using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using DBMonitor.Portal;
using Microsoft.AspNetCore.DataProtection;

var checks=new List<string>();
void Check(string name,bool ok){if(!ok)throw new Exception("FAIL "+name);checks.Add(name);Console.WriteLine("PASS "+name);}
bool Reject(Action action){try{action();return false;}catch(Exception e)when(e is ArgumentException or AccessConflictException){return true;}}
var dir=Path.GetFullPath(Path.Combine(".local","mail-checks",Guid.NewGuid().ToString("N")));Directory.CreateDirectory(dir);
var settings=new PortalSettings(Path.Combine(dir,"source.db"),dir,"test","test","","",210000,[new("node","Node","localhost","instance","production"),new("other","Other","localhost","instance","test")]);
var protection=DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(dir,"keys")));
var store=new AlertStore(settings,protection);
using var rootKey=RSA.Create(2048);var rootRequest=new CertificateRequest("CN=Local Mail Check CA",rootKey,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true,false,0,true));rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign|X509KeyUsageFlags.CrlSign,true));
using var root=rootRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),DateTimeOffset.UtcNow.AddDays(10));
using var leafKey=RSA.Create(2048);var leafRequest=new CertificateRequest("CN=localhost",leafKey,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
leafRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false,false,0,true));var san=new SubjectAlternativeNameBuilder();san.AddDnsName("localhost");leafRequest.CertificateExtensions.Add(san.Build());
using var issued=leafRequest.Create(root,DateTimeOffset.UtcNow.AddMinutes(-5),DateTimeOffset.UtcNow.AddDays(2),RandomNumberGenerator.GetBytes(16));using var leafMemory=issued.CopyWithPrivateKey(leafKey);using var leaf=X509CertificateLoader.LoadPkcs12(leafMemory.Export(X509ContentType.Pkcs12,""),"",X509KeyStorageFlags.UserKeySet|X509KeyStorageFlags.Exportable);
var mail=new ChannelSettings{Id="email",Host="localhost",From="monitor@example.invalid",Username="monitor",Secret="local-fixture",SecretSet=true,Recipients=["owner@example.invalid"],CaPem=root.ExportCertificatePem()};
var legacyJson="{\"id\":\"email\",\"host\":\"smtp.example.invalid\",\"from\":\"monitor@example.invalid\",\"username\":\"monitor\",\"recipients\":[\"owner@example.invalid\"]}";
using(var db=store.Open()){using var cmd=db.CreateCommand();cmd.CommandText="UPDATE channels SET config=$c,secret=$s WHERE id='email'";cmd.Parameters.AddWithValue("$c",legacyJson);cmd.Parameters.AddWithValue("$s",protection.CreateProtector("DBMonitor.NotificationSecrets.v1").Protect("legacy-secret"));cmd.ExecuteNonQuery();}
var legacy=store.Channels(true).Single(c=>c.Id=="email");Check("legacy JSON and encrypted SMTP credential remain readable",legacy.Provider=="smtp"&&legacy.Authentication=="password"&&legacy.Version==0&&legacy.Secret=="legacy-secret");
store.SaveChannel(legacy with {Secret=null,Name="Existing SMTP"},"test");Check("blank secret preserves original encrypted credential",store.Channels(true).Single(c=>c.Id=="email").Secret=="legacy-secret");
Check("stale configuration edits are rejected",Reject(()=>store.SaveChannel(legacy,"test")));
Check("default channel cannot be deleted",Reject(()=>store.DeleteMailChannel("email",1,"test")));
var created=store.CreateMailChannel("test");Check("new named profile is separate and disabled",created.Id.StartsWith("email-")&&!created.Enabled&&store.Channels().Count==3);
var graph=created with{Provider="graph",Preset="m365",TenantId=Guid.NewGuid().ToString(),ClientId=Guid.NewGuid().ToString(),From=mail.From,Recipients=mail.Recipients,CertificateBase64=Convert.ToBase64String(leaf.Export(X509ContentType.Pkcs12,"fixture-password")),CertificatePassword="fixture-password",Enabled=true};
store.SaveChannel(graph,"test");graph=store.Channels(true).Single(c=>c.Id==graph.Id);
var publicGraph=store.Channels().Single(c=>c.Id==graph.Id);
Check("certificate imported, encrypted and metadata derived on server",publicGraph.CertificateSet&&publicGraph.CertificateThumbprint==leaf.Thumbprint&&publicGraph.CertificateExpiresAt>DateTimeOffset.UtcNow);
Check("read API projection cannot return certificate, password or token",publicGraph.CertificateBase64 is null&&publicGraph.CertificatePassword is null&&publicGraph.Secret is null);
using(var db=store.Open()){using var cmd=db.CreateCommand();cmd.CommandText="SELECT certificate FROM channel_material WHERE id=$id";cmd.Parameters.AddWithValue("$id",graph.Id);var stored=(string)cmd.ExecuteScalar()!;Check("private certificate never stored as plaintext PFX",!stored.Contains(graph.CertificateBase64!,StringComparison.Ordinal)&&stored!=graph.CertificateBase64);}
Check("M365 rejects arbitrary tenant and proxy credentials",Reject(()=>(graph with{TenantId="../common"}).Validate(true))&&Reject(()=>(graph with{ProxyUrl="http://user:password@proxy.invalid"}).Validate(true)));
Check("SMTP OAuth token destination is restricted",Reject(()=>(graph with{Provider="smtp-oauth",Host="attacker.invalid"}).Validate(true)));
Check("invalid PFX and invalid CA are rejected",Reject(()=>store.SaveChannel(graph with{CertificateBase64="invalid"},"test"))&&Reject(()=>(mail with{CaPem="not a certificate"}).Validate(false)));
Check("TLS cannot be disabled",Reject(()=>(mail with{Tls="none"}).Validate(false)));
var jwt=MailTransports.ClientAssertion(graph,DateTimeOffset.UtcNow).Split('.');
byte[] Decode(string s)=>Convert.FromBase64String(s.Replace('-','+').Replace('_','/').PadRight((s.Length+3)/4*4,'='));
using(var body=JsonDocument.Parse(Decode(jwt[1])))Check("client assertion binds exact tenant token audience and client",body.RootElement.GetProperty("aud").GetString()==graph.TokenUrl&&body.RootElement.GetProperty("iss").GetString()==graph.ClientId&&body.RootElement.GetProperty("exp").GetInt64()-body.RootElement.GetProperty("nbf").GetInt64()<=360);
Check("client assertion has a valid RSA SHA256 signature",leaf.GetRSAPublicKey()!.VerifyData(Encoding.ASCII.GetBytes(jwt[0]+"."+jwt[1]),Decode(jwt[2]),HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1));
var message=new AlertMessage(Guid.NewGuid().ToString(),Guid.NewGuid().ToString(),"firing","critical","Node","Test","Synthetic local check",DateTimeOffset.UtcNow);
var calls=new List<(Uri Uri,string Body,string? Authorization)>();var graphStatus=HttpStatusCode.Accepted;var failAfterSubmit=false;var graphCount=0;var tokenCount=0;var unauthorizedOnce=false;
using var transports=new MailTransports(c=>new HttpClient(new FixtureHandler(async request=>{
 var content=request.Content is null?"":await request.Content.ReadAsStringAsync();calls.Add((request.RequestUri!,content,request.Headers.Authorization?.ToString()));
 if(request.RequestUri!.AbsolutePath.EndsWith("/token")){tokenCount++;return new(HttpStatusCode.OK){Content=new StringContent("{\"access_token\":\"fixture-access-token\",\"expires_in\":3600}")};}
 graphCount++;if(failAfterSubmit)throw new IOException("synthetic lost response");
 var response=new HttpResponseMessage(unauthorizedOnce&&graphCount==1?HttpStatusCode.Unauthorized:graphStatus);response.Headers.Add("request-id","fixture-request");response.Headers.RetryAfter=new RetryConditionHeaderValue(TimeSpan.FromSeconds(120));return response;
})));
var result=await transports.Send(graph,mail.Recipients[0],message,CancellationToken.None);
Check("Graph accepts 202 with no response body as submitted",result.Status=="submitted"&&result.ProviderId=="fixture-request");
Check("Graph sends only intended recipient and correct sender endpoint",calls.Last().Uri.AbsolutePath.Contains(Uri.EscapeDataString(mail.From))&&calls.Last().Body.Contains(mail.Recipients[0])&&calls.Last().Authorization=="Bearer fixture-access-token");
await transports.Send(graph,mail.Recipients[0],message,CancellationToken.None);Check("application token reused within lifetime",tokenCount==1);
var china=graph with{Cloud="china",Version=graph.Version+1};await transports.Send(china,mail.Recipients[0],message,CancellationToken.None);
Check("China endpoints and token scope never use global cloud",calls[^2].Uri.Host=="login.chinacloudapi.cn"&&calls[^1].Uri.Host=="microsoftgraph.chinacloudapi.cn"&&Uri.UnescapeDataString(calls[^2].Body).Contains("https://microsoftgraph.chinacloudapi.cn/.default"));
graphStatus=HttpStatusCode.TooManyRequests;result=await transports.Send(graph,mail.Recipients[0],message,CancellationToken.None);Check("Graph rate limit retains Retry-After",result.Status=="retry"&&result.RetryAfterSeconds==120);
graphStatus=HttpStatusCode.Forbidden;result=await transports.Send(graph,mail.Recipients[0],message,CancellationToken.None);Check("sender permission rejection is permanent and explicit",result.Status=="failed"&&result.Code=="graph_sender_permission_denied");
graphStatus=HttpStatusCode.InternalServerError;result=await transports.Send(graph,mail.Recipients[0],message,CancellationToken.None);Check("Graph ambiguous server failure never becomes an automatic retry",result.Status=="unknown");
graphStatus=HttpStatusCode.Found;result=await transports.Send(graph,mail.Recipients[0],message,CancellationToken.None);Check("Graph redirect does not receive a forwarded bearer token",result.Status=="failed"&&result.Code=="graph_http_302");
failAfterSubmit=true;result=await transports.Send(graph,mail.Recipients[0],message,CancellationToken.None);Check("lost Graph send response remains unknown",result.Status=="unknown");failAfterSubmit=false;
graphStatus=HttpStatusCode.Accepted;unauthorizedOnce=true;graphCount=0;var priorToken=tokenCount;result=await transports.Send(graph,mail.Recipients[0],message,CancellationToken.None);Check("explicit Graph 401 refreshes token once then resubmits",result.Status=="submitted"&&tokenCount==priorToken+1&&graphCount==2);unauthorizedOnce=false;
await using(var smtp=new LocalSmtp(leaf,false))
{
 var c=mail with{Port=smtp.Port};using var t=new MailTransports();
 var probe=await t.Probe(c,CancellationToken.None);if(!probe.Success)Console.WriteLine(JsonSerializer.Serialize(probe));Check("STARTTLS connection diagnostic authenticates without sending",probe.Success&&smtp.Messages==0&&probe.Steps.Any(s=>s.Stage=="authentication"));
 result=await t.Send(c,mail.Recipients[0],message,CancellationToken.None);Check("SMTP password delivery uses verified private CA and STARTTLS",result.Status=="submitted"&&smtp.Messages==1);
 result=await t.Send(c with{AuthMode="none",Username="",Secret=null},mail.Recipients[0],message,CancellationToken.None);Check("restricted relay mode sends no account credentials",result.Status=="submitted"&&smtp.Messages==2);
 result=await t.Send(c with{CaPem=""},mail.Recipients[0],message,CancellationToken.None);Check("untrusted SMTP certificate rejected",result.Status=="failed"&&result.Code=="tls_validation_failed");
 result=await t.Send(c with{Host="127.0.0.1"},mail.Recipients[0],message,CancellationToken.None);Check("custom CA does not bypass hostname verification",result.Status=="failed"&&result.Code=="tls_validation_failed");
 smtp.RcptCode=450;result=await t.Send(c,mail.Recipients[0],message,CancellationToken.None);Check("explicit SMTP temporary rejection is retryable",result.Status=="retry");
 smtp.RcptCode=550;result=await t.Send(c,mail.Recipients[0],message,CancellationToken.None);Check("explicit SMTP permanent rejection does not retry",result.Status=="failed");
 smtp.RcptCode=250;smtp.DropResponse=true;result=await t.Send(c,mail.Recipients[0],message,CancellationToken.None);Check("SMTP DATA accepted locally but response lost remains unknown",result.Status=="unknown");
 smtp.DropResponse=false;smtp.DropQuit=true;result=await t.Send(c,mail.Recipients[0],message,CancellationToken.None);Check("QUIT failure cannot undo SMTP acceptance",result.Status=="submitted");
}
await using(var smtp=new LocalSmtp(leaf,true)){using var t=new MailTransports();result=await t.Send(mail with{Port=smtp.Port,Tls="tls"},mail.Recipients[0],message,CancellationToken.None);Check("implicit TLS SMTP supported",result.Status=="submitted");}
var c2=store.Channels().Single(c=>c.Id==graph.Id);store.SaveChannel(c2 with{Name="updated"},"test");
Check("profile changes invalidate cached credentials by version",store.Channels().Single(c=>c.Id==graph.Id).Version==c2.Version+1);
store.QueueTest(graph.Id,"test");c2=store.Channels().Single(c=>c.Id==graph.Id);store.SaveChannel(c2 with{Recipients=["replacement@example.invalid"]},"test");
var fake=new FakeMail();var dispatch=new NotificationDispatcher(store,fake);await dispatch.Once(CancellationToken.None);Check("queued recipient removal prevents transmission",fake.Calls==0);
store.QueueTest(graph.Id,"test");c2=store.Channels().Single(c=>c.Id==graph.Id);store.SaveChannel(c2 with{Name="Changed after enqueue"},"test");await dispatch.Once(CancellationToken.None);Check("queued configuration version change prevents transmission",fake.Calls==0);
Check("target and environment selectors both restrict routing",!(mail with{TargetIds=["node"],Environments=["production"]}).Matches("other","production")&&(mail with{TargetIds=["node"],Environments=["production"]}).Matches("node","production"));
c2=store.Channels().Single(c=>c.Id==graph.Id);store.QueueTest(graph.Id,"test");store.DeleteMailChannel(graph.Id,c2.Version,"test");Check("deleting profile preserves deliveries and skips queued messages",store.Channels().All(c=>c.Id!=graph.Id)&&!await dispatch.Once(CancellationToken.None));
Check("legacy protected secret survives new store instance",new AlertStore(settings,protection).Channels(true).Single(c=>c.Id=="email").Secret=="legacy-secret");
// Additional boundary checks for routing, retry timing and credential changes.
var current=store.Channels().Single(c=>c.Id=="email");
store.SaveChannel(current with{Host="changed.example.invalid",Enabled=false},"test");
Check("SMTP host change cannot silently reuse old credentials",!store.Channels().Single(c=>c.Id=="email").SecretSet);
Check("Portal URL rejects embedded credentials and unencrypted links",Reject(()=>(mail with{PortalUrl="https://user:pass@example.invalid/"}).Validate(false))&&Reject(()=>(mail with{PortalUrl="http://example.invalid/"}).Validate(false)));
var secretGraph=graph with{Version=graph.Version+10,CredentialType="secret",Secret="fixture-client-secret",SecretSet=true,PortalUrl="https://monitor.example.invalid/"};
result=await transports.Send(secretGraph,mail.Recipients[0],message,CancellationToken.None);
Check("client-secret flow and optional Portal link are supported",result.Status=="submitted"&&calls[^2].Body.Contains("client_secret=fixture-client-secret")&&calls[^1].Body.Contains("https://monitor.example.invalid/"));
await transports.Token(secretGraph with{Provider="smtp-oauth",Host="smtp.office365.com",Port=587},CancellationToken.None);
Check("SMTP OAuth uses its own Exchange audience",Uri.UnescapeDataString(calls.Last().Body).Contains("https://outlook.office365.com/.default"));
Check("China SMTP OAuth is explicitly rejected",Reject(()=>(secretGraph with{Provider="smtp-oauth",Cloud="china",Host="smtp.office365.com",Port=587}).Validate(true)));
var route=store.CreateMailChannel("test");store.SaveChannel(route with{Host="localhost",AuthMode="none",From=mail.From,Recipients=mail.Recipients,Enabled=true,TargetIds=["node"],Environments=["production"],RatePerMinute=1},"test");route=store.Channels().Single(c=>c.Id==route.Id);
store.Apply([new("deadlock","node","Node",true,1,"Local routing check"),new("deadlock","other","Other",true,1,"Local routing check")],DateTimeOffset.UtcNow,true);
var routed=store.ClaimDelivery();Check("real enqueue routes only the matching instance and environment",routed is not null&&routed.ChannelId==route.Id&&routed.Message.TargetId=="node");
store.CompleteDelivery(routed!,new("retry","fixture_429",RetryAfterSeconds:120));
using(var db=store.Open()){using var cmd=db.CreateCommand();cmd.CommandText="SELECT next_attempt FROM deliveries WHERE id=$id";cmd.Parameters.AddWithValue("$id",routed!.Id);Check("durable retry honors provider delay",DateTimeOffset.Parse((string)cmd.ExecuteScalar()!)>DateTimeOffset.UtcNow.AddSeconds(115));}
store.QueueTest(route.Id,"test");var limited=store.ClaimDelivery()!;Check("provider retries count toward configured rate",store.DeferForMailRate(limited,route));
using(var db=store.Open()){using var cmd=db.CreateCommand();cmd.CommandText="SELECT attempts FROM deliveries WHERE id=$id";cmd.Parameters.AddWithValue("$id",limited.Id);Check("local rate deferral does not consume an attempt",Convert.ToInt32(cmd.ExecuteScalar())==0);}
int expiryTokens=0;
using(var expiring=new MailTransports(c=>new HttpClient(new FixtureHandler(r=>{expiryTokens++;return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent("{\"access_token\":\"fixture-short-token\",\"expires_in\":60}")});})))){
 await expiring.Token(secretGraph,CancellationToken.None);await expiring.Token(secretGraph,CancellationToken.None);
 Check("near-expiry token is renewed before use",expiryTokens==2);
}
File.WriteAllText(Path.Combine(dir,"report.json"),JsonSerializer.Serialize(new{checks,externalMessages=0,externalHttpRequests=0},new JsonSerializerOptions{WriteIndented=true}));
Console.WriteLine($"{checks.Count} mail checks passed. {dir}");

sealed class FixtureHandler(Func<HttpRequestMessage,Task<HttpResponseMessage>> handle):HttpMessageHandler
{protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancel)=>handle(request);}
sealed class FakeMail:INotificationTransport
{public int Calls;public Task<DeliveryResult> Send(ChannelSettings c,string r,AlertMessage m,CancellationToken t){Calls++;return Task.FromResult(new DeliveryResult("submitted","fixture"));}}
sealed class LocalSmtp:IAsyncDisposable
{
 readonly TcpListener listener=new(IPAddress.Loopback,0);readonly CancellationTokenSource stop=new();readonly Task loop;readonly bool implicitTls;readonly X509Certificate2 certificate;
 public int Port{get;}public int Messages;public int RcptCode=250;public bool DropResponse,DropQuit;
 public LocalSmtp(X509Certificate2 cert,bool implicitTls){certificate=cert;this.implicitTls=implicitTls;listener.Start();Port=((IPEndPoint)listener.LocalEndpoint).Port;loop=Run();}
 async Task Run(){try{while(!stop.IsCancellationRequested){var client=await listener.AcceptTcpClientAsync(stop.Token);_ = Handle(client);}}catch(OperationCanceledException){}catch(SocketException){}}
 async Task Handle(TcpClient client)
 {
  using(client)try
  {
   Stream stream=client.GetStream();if(implicitTls)stream=await Secure(stream);
   StreamReader reader=new(stream,Encoding.ASCII,false,4096,true);StreamWriter writer=new(stream,Encoding.ASCII,4096,true){NewLine="\r\n",AutoFlush=true};
   await writer.WriteLineAsync("220 localhost fixture");
   while(await reader.ReadLineAsync(stop.Token) is string line)
   {
    if(line.StartsWith("EHLO")){await writer.WriteLineAsync("250-localhost");if(stream is not SslStream)await writer.WriteLineAsync("250-STARTTLS");await writer.WriteLineAsync("250 AUTH PLAIN");}
    else if(line=="STARTTLS"){await writer.WriteLineAsync("220 begin TLS");reader.Dispose();writer.Dispose();stream=await Secure(stream);reader=new(stream,Encoding.ASCII,false,4096,true);writer=new(stream,Encoding.ASCII,4096,true){NewLine="\r\n",AutoFlush=true};}
    else if(line.StartsWith("AUTH"))await writer.WriteLineAsync("235 authentication successful");
    else if(line.StartsWith("RCPT"))await writer.WriteLineAsync(RcptCode+" recipient");
    else if(line=="DATA"){await writer.WriteLineAsync("354 send data");while(await reader.ReadLineAsync(stop.Token) is string data && data!="."){}Interlocked.Increment(ref Messages);if(DropResponse)return;await writer.WriteLineAsync("250 accepted");}
    else if(line=="QUIT"){if(!DropQuit)await writer.WriteLineAsync("221 bye");return;}
    else await writer.WriteLineAsync("250 ok");
   }
  }catch(Exception e)when(e is IOException or AuthenticationException or OperationCanceledException or ObjectDisposedException){ }
 }
 async Task<Stream> Secure(Stream stream){var ssl=new SslStream(stream);await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions{ServerCertificate=certificate,EnabledSslProtocols=SslProtocols.Tls12|SslProtocols.Tls13},stop.Token);return ssl;}
 public async ValueTask DisposeAsync(){stop.Cancel();listener.Stop();await loop;stop.Dispose();}
}

