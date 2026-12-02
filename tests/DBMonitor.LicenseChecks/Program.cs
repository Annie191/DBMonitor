using System.Security.Cryptography;
using System.Text;
using DBMonitor.Licensing;
using DBMonitor.Infrastructure;
using Microsoft.Data.Sqlite;

var root=Path.GetFullPath(Path.Combine(".local","license-checks",Guid.NewGuid().ToString("N")));Directory.CreateDirectory(root);
using var issuer=ECDsa.Create(ECCurve.NamedCurves.nistP256);var keys=new Dictionary<string,string>{{"test",issuer.ExportSubjectPublicKeyInfoPem()}};
var clock=new TestClock(new DateTimeOffset(2026,1,31,4,0,0,TimeSpan.Zero));int checks=0;
void Check(string name,bool ok){if(!ok)throw new Exception(name);checks++;Console.WriteLine("PASS "+name);}
bool Reject(Action action,string? code=null){try{action();return false;}catch(LicenseException e){return code is null||e.Code==code;}}
LicenseStore New(string name){var dir=Path.Combine(root,name);Directory.CreateDirectory(dir);return new(Path.Combine(dir,"control.db"),keys,clock);}
var store=New("main");Check("uninitialized does not auto-start trial",store.Status().State=="uninitialized");store.Initialize();
var trial=store.Status(2);Check("trial is one calendar month with month-end clamping",trial.State=="trial"&&trial.Allowed&&trial.ExpiresAtUtc==new DateTimeOffset(2026,2,28,4,0,0,TimeSpan.Zero));
Check("re-initialization cannot reset trial",Reject(store.Initialize,"already_initialized"));
var reopened=new LicenseStore(Path.Combine(root,"main","control.db"),keys,clock);Check("restart retains identity and trial start",reopened.Status().InstallationId==trial.InstallationId&&reopened.Status().TrialStartedAtUtc==trial.TrialStartedAtUtc);
var request=store.Request();LicenseFormat.VerifyRequest(request);Check("activation request has valid installation proof",request.InstallationId==trial.InstallationId&&!LicenseFormat.Write(request).Contains("PRIVATE KEY"));
Check("modified deployment request rejected",Reject(()=>LicenseFormat.VerifyRequest(request with{InstallationId=Guid.NewGuid()}),"invalid_request"));
LicenseClaims Claims(long seq=1,int max=10)=>new(1,ProductIdentity.Product,ProductIdentity.Owner,Guid.NewGuid(),"Test customer",request.InstallationId,request.InstallationKeyThumbprint,seq,"subscription",clock.GetUtcNow(),clock.GetUtcNow().AddMinutes(-1),clock.GetUtcNow().AddYears(1),null,max);
string Sign(LicenseClaims c)=>LicenseFormat.Sign(c,"test",issuer);
var original=Claims();var token=Sign(original);Check("valid issuer signature accepted",LicenseFormat.Verify(token,keys)==original);
var parts=token.Split('.');var changed=original with{MaxInstances=200};var forged=parts[0]+"."+LicenseFormat.Encode(Encoding.UTF8.GetBytes(LicenseFormat.Write(changed)))+"."+parts[2];
Check("modified quota cannot forge signature",Reject(()=>LicenseFormat.Verify(forged,keys),"invalid_signature"));
using(var foreign=ECDsa.Create(ECCurve.NamedCurves.nistP256)){Check("self signed license not accepted",Reject(()=>LicenseFormat.Verify(LicenseFormat.Sign(original,"test",foreign),keys),"invalid_signature"));}
Check("unknown issuer rejected",Reject(()=>LicenseFormat.Verify(LicenseFormat.Sign(original,"foreign",issuer),keys),"untrusted_issuer"));
var badHeader=LicenseFormat.Encode(Encoding.UTF8.GetBytes("{\"alg\":\"none\",\"typ\":\"dbmonitor-license+jws\",\"kid\":\"test\"}"));
Check("none algorithm rejected",Reject(()=>LicenseFormat.Verify(badHeader+"."+parts[1]+"."+parts[2],keys),"untrusted_issuer"));
Check("duplicate JSON fields rejected",Reject(()=>LicenseFormat.Read<IssuerPublicKey>("{\"keyId\":\"a\",\"KeyId\":\"b\",\"publicKeyPem\":\"x\"}"),"invalid_format"));
Check("public key injection header rejected",Reject(()=>LicenseFormat.Verify(LicenseFormat.Encode(Encoding.UTF8.GetBytes("{\"alg\":\"ES256\",\"typ\":\"dbmonitor-license+jws\",\"kid\":\"test\",\"jku\":\"https://attacker.invalid\"}"))+"."+parts[1]+"."+parts[2],keys),"invalid_format"));
Check("oversized license rejected before parsing",Reject(()=>LicenseFormat.Verify(new string('x',16385),keys),"invalid_format"));
Check("preview does not apply license",store.Preview(token,2)==original&&store.Status().State=="trial");
Check("wrong deployment rejected",Reject(()=>NewInitialized("other").Preview(token,0),"binding_mismatch"));
LicenseStore NewInitialized(string name){var s=New(name);s.Initialize();return s;}
Check("future license does not replace trial",Reject(()=>store.Preview(Sign(original with{NotBeforeUtc=clock.GetUtcNow().AddDays(1)}),2),"not_yet_valid")&&store.Status().State=="trial");
Check("expired file rejected",Reject(()=>store.Preview(Sign(original with{NotBeforeUtc=clock.GetUtcNow().AddDays(-2),ExpiresAtUtc=clock.GetUtcNow().AddDays(-1)}),2),"expired"));
Check("insufficient quota rejected",Reject(()=>store.Preview(Sign(original with{MaxInstances=1}),2),"over_limit"));
store.Import(token,trial.Version,(_,_)=>2,"admin");var active=store.Status(2);Check("import activates signed entitlement",active.Allowed&&active.State=="licensed"&&active.MaxInstances==10&&active.Version==2);
var renewalRequest=store.Request();LicenseFormat.VerifyRequest(renewalRequest);Check("renewal request carries signed sequence for restored issuer",renewalRequest.LastLicenseSequence==1&&Reject(()=>LicenseFormat.VerifyRequest(renewalRequest with{LastLicenseSequence=2}),"invalid_request"));
Check("corrupt upload preserves valid license",Reject(()=>store.Import(forged,active.Version,(_,_)=>2,"admin"))&&store.Status().License?.LicenseId==original.LicenseId);
store.Import(token,active.Version,(_,_)=>2,"admin");Check("identical import is idempotent",store.Status().Version==active.Version);
Check("reused sequence with different terms rejected",Reject(()=>store.Preview(Sign(Claims()),2),"old_license"));
Check("outdated preview version cannot overwrite license",Reject(()=>store.Import(Sign(Claims(2)),trial.Version,(_,_)=>2,"admin"),"version_conflict"));
Check("quota enforced independently of UI",!store.Status(11).Allowed&&store.Status(11).State=="over_limit");
var permanent=Claims(2) with{LicenseType="perpetual",ExpiresAtUtc=null,MaintenanceUntilUtc=clock.GetUtcNow().AddDays(-1)};store.Import(Sign(permanent),active.Version,(_,_)=>2,"admin");
Check("maintenance expiry does not end perpetual use",store.Status(2).Allowed&&store.Status(2).ExpiresAtUtc is null);
clock.Advance(TimeSpan.FromDays(40));Check("expired trial pauses at runtime without restart",reopened.Status().Allowed&&NewTrialExpiry());
bool NewTrialExpiry(){var s=NewInitialized("expires");clock.Advance(TimeSpan.FromDays(32));return s.Status().State=="expired"&&!s.Status().Allowed;}
var timed=NewInitialized("time");clock.Advance(TimeSpan.FromMinutes(10));Check("clock forward by elapsed time stays valid",timed.Status().Allowed);clock.AdjustWall(TimeSpan.FromHours(-1));Check("backdating clock pauses monitoring",timed.Status().State=="clock_error");clock.AdjustWall(TimeSpan.FromHours(1));Check("restored correct time resumes unchanged entitlement",timed.Status().Allowed);
var damaged=NewInitialized("damaged");using(var db=new SqliteConnection("Data Source="+Path.Combine(root,"damaged","control.db"))){db.Open();using var c=db.CreateCommand();c.CommandText="UPDATE license_state SET value=replace(value,'2026','2025') WHERE name='identity'";c.ExecuteNonQuery();}
Check("editing trial dates invalidates local signed state",damaged.Status().State=="invalid");
var infraDir=Path.Combine(root,"infra");Directory.CreateDirectory(infraDir);var path=Path.Combine(infraDir,"control.db");var licensing=new LicenseStore(path,keys,clock);var control=new ControlStore(path){Licensing=licensing};licensing.Initialize();
control.SaveCollector(new("a","Agent A"),0,false,"test");control.SaveCollector(new("b","Agent B"),1,false,"test");
control.SaveTarget(new("sql1","SQL 1","test","sql1",1433,"master","instance",true,true,["a","b"],"a"),2,"test");
control.SaveTarget(new("listener","Listener","test","ag",3433,"master","listener",true,true,["a","b"],"a"),3,"test");
Check("two agents and listener only consume one instance",control.LicensedInstanceCount()==1);
var q=licensing.Request();var limited=Claims(1,1) with{InstallationId=q.InstallationId,InstallationKeyThumbprint=q.InstallationKeyThumbprint,NotBeforeUtc=clock.GetUtcNow().AddMinutes(-1),ExpiresAtUtc=clock.GetUtcNow().AddHours(1)};
licensing.Import(Sign(limited),1,ControlStore.LicensedInstanceCount,"admin");
Check("configuration transaction rejects over quota",Reject(()=>control.SaveTarget(new("sql2","SQL 2","test","sql2",1433,"master","instance",true,true,["a"],"a"),4,"test"),"LICENSE_LIMIT")&&control.Read().Targets.Count==2);
Check("assignment carries local offline license deadline",control.Assignment("a").License is {Allowed:true} directive&&directive.ValidUntil==limited.ExpiresAtUtc);
clock.Advance(TimeSpan.FromHours(2));Check("assignment signals expiry",control.Assignment("a").License is {Allowed:false,State:"expired"});
control.SaveTarget(control.Read().Targets.Single(t=>t.Id=="sql1") with{Enabled=false},4,"test");Check("expired account may reduce allocation for renewal",control.LicensedInstanceCount()==0);
var revisionBeforeCapability=control.Read().Revision;
control.RecordEngineCapabilities("a","sqlserver,mysql");control.RecordEngineCapabilities("a",null);
Check("capability revision invalidation works while license is expired",control.Read().Revision==revisionBeforeCapability+2&&control.Assignment("a").License is {Allowed:false});
var unchangedCapabilityRevision=control.Read().Revision;control.RecordEngineCapabilities("a",null);
Check("expired license repeated capability does not cause revision churn",control.Read().Revision==unchangedCapabilityRevision);
Console.WriteLine($"{checks} license checks passed.");

sealed class TestClock(DateTimeOffset initial):TimeProvider
{
    DateTimeOffset utc=initial;long ticks;
    public override DateTimeOffset GetUtcNow()=>utc;
    public override long GetTimestamp()=>ticks;
    public override long TimestampFrequency=>TimeSpan.TicksPerSecond;
    public void Advance(TimeSpan time){utc+=time;ticks+=time.Ticks;}
    public void AdjustWall(TimeSpan time)=>utc+=time;
}
