using System.Text.Json;
using DBMonitor.Contracts;
using DBMonitor.Infrastructure;
using DBMonitor.Licensing;
using Microsoft.Data.Sqlite;

var root=Path.GetFullPath(Path.Combine(".local","collector-deletion-checks",Guid.NewGuid().ToString("N")));Directory.CreateDirectory(root);
var store=new ControlStore(Path.Combine(root,"control.db"));int checks=0;
void Check(string name,bool valid){if(!valid)throw new Exception(name);checks++;Console.WriteLine("PASS "+name);}
void Reject(string name,Action action){try{action();throw new Exception(name);}catch(ArgumentException){Check(name,true);}}
long Revision()=>store.Read().Revision;
long Count(string table,string where=""){using var db=store.Open();return Convert.ToInt64(ControlStore.Rows(db,null,"SELECT count(*) n FROM "+table+where)[0]["n"]);}
var a=store.SaveCollector(new("agent-a","Agent A"),0,false,"admin");
var b=store.SaveCollector(new("agent-b","Agent B"),1,false,"admin");
var target=new ManagedTarget("sql","SQL","Test","sql.invalid",1433,"master","instance",false,true,["agent-a","agent-b"],"agent-a");
store.SaveTarget(target,Revision(),"admin");
Reject("preferred agent cannot be deleted while bound",()=>store.DeleteCollector("agent-a",Revision(),"agent-a","admin"));
Reject("backup agent cannot be deleted while bound",()=>store.DeleteCollector("agent-b",Revision(),"agent-b","admin"));
store.SaveTarget(target with{Enabled=false},Revision(),"admin");
var before=JsonSerializer.Serialize(store.Read(),Wire.Json);
Reject("disabled target still protects its binding",()=>store.DeleteCollector("agent-a",Revision(),"agent-a","admin"));
Check("blocked deletion preserves configuration and both tokens",JsonSerializer.Serialize(store.Read(),Wire.Json)==before&&store.Authenticate("Bearer "+a.Token)!=null&&store.Authenticate("Bearer "+b.Token)!=null&&Count("collector_retirements")==0);
store.SaveTarget(target with{Collectors=["agent-b"],PreferredCollector="agent-b"},Revision(),"admin");
Reject("exact identity confirmation required",()=>store.DeleteCollector("agent-a",Revision(),"AGENT-A","admin"));
Reject("stale revision cannot delete",()=>store.DeleteCollector("agent-a",0,"agent-a","admin"));
Reject("missing agent cannot delete",()=>store.DeleteCollector("missing",Revision(),"missing","admin"));
store.Heartbeat("agent-a",new("TEST-A","1.1.0",Revision(),0));
store.AddDiagnostics([new(Guid.NewGuid(),DateTimeOffset.UtcNow,"agent","info","service_started","agent-a","","",new(){["version"]="1.1.0"})]);
var preservedTargets=JsonSerializer.Serialize(store.Read().Targets,Wire.Json);var revision=Revision();
store.DeleteCollector("agent-a",revision,"agent-a","administrator");
Check("unbound agent removed with one revision increment",Revision()==revision+1&&store.Read().Collectors.All(c=>c.Id!="agent-a"));
Check("other agent and monitor configuration preserved",store.Authenticate("Bearer "+b.Token)?.Id=="agent-b"&&JsonSerializer.Serialize(store.Read().Targets,Wire.Json)==preservedTargets);
Check("deleted token is revoked",store.Authenticate("Bearer "+a.Token)==null&&Count("collector_tokens"," WHERE id='agent-a'")==0);
Check("deleted heartbeat removed",Count("heartbeats"," WHERE collector_id='agent-a'")==0);
store.Heartbeat("agent-a",new("TEST-A","1.1.0",revision,0));
Check("in-flight heartbeat cannot recreate deleted entry",Count("heartbeats"," WHERE collector_id='agent-a'")==0);
Check("diagnostic history retained",Count("diagnostics"," WHERE collector_id='agent-a'")==1);
Check("deletion actor and identity audited",Count("control_audit"," WHERE action='collector_deleted' AND actor='administrator' AND subject='agent-a'")==1);
Reject("manual registration cannot reuse deleted ID",()=>store.SaveCollector(new("agent-a","New"),Revision(),false,"admin"));
Reject("repeat deletion is rejected without another revision",()=>store.DeleteCollector("agent-a",Revision(),"agent-a","admin"));
Check("deleted identity remains revoked after reopen",new ControlStore(Path.Combine(root,"control.db")).Authenticate("Bearer "+a.Token)==null);

var code=JsonSerializer.SerializeToElement(store.CreateEnrollmentCode("Delete test",24,10,"admin"));
var credential=Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
var request=new EnrollmentRequest("enrolled","NODE","1.1.0",credential);
var authorization="Bearer "+code.GetProperty("code").GetString();
store.RegisterEnrollment(authorization,request,"127.0.0.1");
store.ApproveEnrollment("enrolled",new("Enrolled","Test",60,[],Revision()),"admin");
// A long-running Agent last polled enrollment months ago; deletion starts terminal retention now.
using(var db=store.Open())ControlStore.Run(db,null,"UPDATE enrollments SET last_seen=$old WHERE collector_id='enrolled'",("$old",DateTimeOffset.UtcNow.AddDays(-91).ToString("O")));
store.DeleteCollector("enrolled",Revision(),"enrolled","admin");
Check("approved enrollment loses authentication",store.Authenticate("Bearer "+credential)==null);
Check("old Agent receives a compatible denied enrollment status",store.GetEnrollmentStatus("enrolled","Bearer "+credential)?.Status=="rejected");
var overview=JsonSerializer.SerializeToElement(store.EnrollmentOverview(),Wire.Json);
Check("Portal review history shows deleted",overview.GetProperty("requests").EnumerateArray().Single(e=>e.GetProperty("collectorId").GetString()=="enrolled").GetProperty("status").GetString()=="deleted");
Check("original enrollment cannot reappear or be approved",store.RegisterEnrollment(authorization,request,"127.0.0.1")==null);
Reject("deleted enrollment cannot be approved again",()=>store.ApproveEnrollment("enrolled",new("Again","Test",60,[],Revision()),"admin"));
using(var db=store.Open())ControlStore.Run(db,null,"UPDATE enrollments SET last_seen=$old WHERE collector_id='enrolled'",("$old",DateTimeOffset.UtcNow.AddDays(-91).ToString("O")));
store.EnrollmentOverview();
Check("retirement survives enrollment history cleanup",Count("enrollments"," WHERE collector_id='enrolled'")==0&&store.RegisterEnrollment(authorization,request,"127.0.0.1")==null);
Reject("manual reuse also stays denied after history cleanup",()=>store.SaveCollector(new("enrolled","Again"),Revision(),false,"admin"));

var rollback=store.SaveCollector(new("rollback","Rollback"),Revision(),false,"admin");
store.Heartbeat("rollback",new("NODE","1.1.0",Revision(),0));var oldRevision=Revision();
using(var db=store.Open())ControlStore.Run(db,null,"CREATE TRIGGER fail_retirement BEFORE INSERT ON collector_retirements WHEN NEW.id='rollback' BEGIN SELECT RAISE(ABORT,'fixture'); END");
try{store.DeleteCollector("rollback",oldRevision,"rollback","admin");throw new Exception("accepted failed retirement");}catch(SqliteException){ }
Check("transaction failure rolls back configuration, credentials and heartbeat",Revision()==oldRevision&&store.Authenticate("Bearer "+rollback.Token)!=null&&Count("heartbeats"," WHERE collector_id='rollback'")==1&&Count("control_audit"," WHERE action='collector_deleted' AND subject='rollback'")==0);
using(var db=store.Open())ControlStore.Run(db,null,"DROP TRIGGER fail_retirement");

var race=store.SaveCollector(new("race","Race"),Revision(),false,"admin");var raceRevision=Revision();
bool Attempt(Action action){try{action();return true;}catch(ArgumentException){return false;}}
var outcomes=await Task.WhenAll(Task.Run(()=>Attempt(()=>store.DeleteCollector("race",raceRevision,"race","admin"))),Task.Run(()=>Attempt(()=>store.SaveTarget(target with{Id="race-sql",Collectors=["race"],PreferredCollector="race"},raceRevision,"admin"))));
var document=store.Read();
Check("concurrent binding and deletion cannot leave dangling references",outcomes.Count(x=>x)==1&&document.Targets.All(t=>t.Collectors.All(id=>document.Collectors.Any(c=>c.Id==id))));

var clock=new TestClock();var licensed=new ControlStore(Path.Combine(root,"licensed.db"));var licensing=new LicenseStore(Path.Combine(root,"licensed.db"),clock:clock);licensing.Initialize();licensed.Licensing=licensing;
licensed.SaveCollector(new("retire-expired","Expired"),0,false,"admin");clock.Now=clock.Now.AddMonths(2);licensing=new LicenseStore(Path.Combine(root,"licensed.db"),clock:clock);licensed.Licensing=licensing;
Check("trial is expired for retirement fixture",licensing.Status().State=="expired");
licensed.DeleteCollector("retire-expired",1,"retire-expired","admin");
Check("retirement remains available after expiry",licensed.Read().Collectors.Count==0);
try{licensed.SaveCollector(new("new-agent","New"),2,false,"admin");throw new Exception("license bypass");}catch(LicenseException){Check("normal additions remain subject to license",true);}
Console.WriteLine($"{checks} collector deletion checks passed.");

sealed class TestClock:TimeProvider{public DateTimeOffset Now=DateTimeOffset.UtcNow;public override DateTimeOffset GetUtcNow()=>Now;}
