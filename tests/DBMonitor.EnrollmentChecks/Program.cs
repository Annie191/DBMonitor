using DBMonitor.Contracts;
using DBMonitor.Infrastructure;
using System.Text.Json;
using System.Security.Cryptography;

var root=Path.GetFullPath(Path.Combine(".local","enrollment-checks",Guid.NewGuid().ToString("N")));Directory.CreateDirectory(root);
var store=new ControlStore(Path.Combine(root,"control.db"));int checks=0;
void Check(string name,bool ok){if(!ok)throw new Exception(name);checks++;Console.WriteLine("PASS "+name);}
void Reject(string name,Action action){try{action();throw new Exception(name);}catch(ArgumentException){Check(name,true);}}
string Token()=>Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
(string Id,string Code) Code(int count=1){var json=JsonSerializer.SerializeToElement(store.CreateEnrollmentCode("Test",24,count,"admin"));return(json.GetProperty("id").GetString()!,json.GetProperty("code").GetString()!);}
EnrollmentRequest Request(string id)=>new(id,"TEST-NODE","0.9.0",Token());
var original=store.SaveCollector(new("existing","Existing"),0,false,"admin");
store.SaveTarget(new("sql","SQL","Test","sql.test",1433,"master","instance",true,true,["existing"],"existing"),1,"admin");
var c=Code();var r=Request("pending");
Check("invalid code creates no enrollment",store.RegisterEnrollment("Bearer "+Token(),r,"127.0.0.1")==null);
Check("valid code registers pending",store.RegisterEnrollment("Bearer "+c.Code,r,"127.0.0.1")?.Status=="pending");
Check("pending device has no ingestion identity",store.Authenticate("Bearer "+r.DeviceToken)==null);
Check("registration retries are idempotent",store.RegisterEnrollment("Bearer "+c.Code,r,"127.0.0.1")?.Status=="pending");
using(var db=store.Open())Check("retry consumes one code use",Convert.ToInt64(ControlStore.Rows(db,null,"SELECT uses FROM enrollment_codes WHERE id=$id",("$id",c.Id))[0]["uses"])==1);
Check("exhausted code rejects another device",store.RegisterEnrollment("Bearer "+c.Code,Request("second"),"127.0.0.1")==null);
Check("status requires own device credential",store.GetEnrollmentStatus("pending","Bearer "+Token())==null&&store.GetEnrollmentStatus("pending","Bearer "+r.DeviceToken)?.Status=="pending");
var fresh=Code(20);
Check("cannot replace another pending identity",store.RegisterEnrollment("Bearer "+fresh.Code,Request("pending"),"127.0.0.1")==null);
Check("cannot claim existing registered ID",store.RegisterEnrollment("Bearer "+fresh.Code,Request("existing"),"127.0.0.1")==null);
Reject("manual registration cannot override pending ID",()=>store.SaveCollector(new("pending","Override"),2,false,"admin"));
Reject("approval rejects stale revision",()=>store.ApproveEnrollment("pending",new("New","ERP",60,["sql"],0),"admin"));
Reject("invalid target rolls back entire approval",()=>store.ApproveEnrollment("pending",new("New","ERP",60,["missing"],2),"admin"));
Check("failed approval does not activate device",store.Authenticate("Bearer "+r.DeviceToken)==null);
var approved=store.ApproveEnrollment("pending",new("New","ERP",60,["sql"],2),"admin");
Check("approval activates only matching device",store.Authenticate("Bearer "+r.DeviceToken)?.Id=="pending"&&store.Authenticate("Bearer "+original.Token)?.Id=="existing");
Check("approval binds as backup preserving preferred",approved.Targets[0].PreferredCollector=="existing"&&approved.Targets[0].Collectors.SequenceEqual(new[]{"existing","pending"}));
Check("environment and review state saved",approved.Collectors.Single(x=>x.Id=="pending").Environment=="ERP"&&store.GetEnrollmentStatus("pending","Bearer "+r.DeviceToken)?.Status=="approved");
Reject("double approval rejected",()=>store.ApproveEnrollment("pending",new("New","ERP",60,[],3),"admin"));
var rejected=Request("rejected");store.RegisterEnrollment("Bearer "+fresh.Code,rejected,"127.0.0.1");store.RejectEnrollment(rejected.CollectorId,"Not our machine","admin");
Check("rejected identity stays denied",store.Authenticate("Bearer "+rejected.DeviceToken)==null&&store.GetEnrollmentStatus("rejected","Bearer "+rejected.DeviceToken)?.Status=="rejected"&&store.RegisterEnrollment("Bearer "+fresh.Code,rejected,"127.0.0.1")?.Status=="rejected");
var exp=Code();using(var db=store.Open())ControlStore.Run(db,null,"UPDATE enrollment_codes SET expires_at=$past WHERE id=$id",("$past",DateTimeOffset.UtcNow.AddHours(-1).ToString("O")),("$id",exp.Id));
Check("expired code rejected",store.RegisterEnrollment("Bearer "+exp.Code,Request("late"),"127.0.0.1")==null);
var revoke=Code();store.RevokeEnrollmentCode(revoke.Id,"admin");Check("revoked code rejected",store.RegisterEnrollment("Bearer "+revoke.Code,Request("revoked"),"127.0.0.1")==null);
var expiredRequest=Request("expired-request");store.RegisterEnrollment("Bearer "+fresh.Code,expiredRequest,"127.0.0.1");
using(var db=store.Open())ControlStore.Run(db,null,"UPDATE enrollments SET expires_at=$past WHERE collector_id='expired-request'",("$past",DateTimeOffset.UtcNow.AddHours(-1).ToString("O")));
Reject("expired pending cannot be approved",()=>store.ApproveEnrollment("expired-request",new("New","ERP",60,[],3),"admin"));
Check("expired pending status returned",store.GetEnrollmentStatus("expired-request","Bearer "+expiredRequest.DeviceToken)?.Status=="expired");
var race=Code();int accepted=0;Parallel.For(0,12,i=>{if(store.RegisterEnrollment("Bearer "+race.Code,Request("race-"+i),"127.0.0.1") is not null)Interlocked.Increment(ref accepted);});
Check("concurrent registration respects single-use quota",accepted==1);
var repeated=Request("repeated");Parallel.For(0,8,i=>store.RegisterEnrollment("Bearer "+fresh.Code,repeated,"127.0.0.1"));
using(var db=store.Open())Check("concurrent retries create one identity",Convert.ToInt64(ControlStore.Rows(db,null,"SELECT count(*) n FROM enrollments WHERE collector_id='repeated'")[0]["n"])==1);
var json=JsonSerializer.Serialize(store.EnrollmentOverview());Check("admin overview excludes credentials and hashes",!json.Contains(c.Code)&&!json.Contains(r.DeviceToken)&&!json.Contains(ControlStore.Hash(r.DeviceToken)));
using(var db=store.Open()){Check("database stores only credential hashes",(string)ControlStore.Rows(db,null,"SELECT device_hash FROM enrollments WHERE collector_id='pending'")[0]["device_hash"]! ==ControlStore.Hash(r.DeviceToken));Check("approval and rejection audited",ControlStore.Rows(db,null,"SELECT action FROM control_audit WHERE action IN('enrollment_approved','enrollment_rejected')").Count==2);}
var rotated=store.SaveCollector(new("pending","New"),3,true,"admin");Check("token rotation revokes enrolled credential",store.Authenticate("Bearer "+r.DeviceToken)==null&&store.Authenticate("Bearer "+rotated.Token)?.Id=="pending"&&rotated.Document.Collectors.Single(x=>x.Id=="pending").Environment=="ERP");
var activeCode=Code();
Reject("active code must be revoked before deletion",()=>store.DeleteEnrollmentCode(activeCode.Id,activeCode.Id,"admin"));
Reject("code deletion requires matching confirmation",()=>store.DeleteEnrollmentCode(revoke.Id,"wrong","admin"));
Reject("code deletion rejects an invalid identifier",()=>store.DeleteEnrollmentCode("bad","bad","admin"));
store.DeleteEnrollmentCode(exp.Id,exp.Id,"admin");
using(var db=store.Open())Check("expired code is removed without a fleet revision change",ControlStore.Rows(db,null,"SELECT id FROM enrollment_codes WHERE id=$id",("$id",exp.Id)).Count==0&&store.Read().Revision==4);
Check("deleted expired code cannot enroll a new identity",store.RegisterEnrollment("Bearer "+exp.Code,Request("deleted-code-new"),"127.0.0.1")==null);
store.DeleteEnrollmentCode(revoke.Id,revoke.Id,"admin");
Reject("repeat deletion reports missing code",()=>store.DeleteEnrollmentCode(revoke.Id,revoke.Id,"admin"));
var pendingCode=Code();var survives=Request("survives-code-deletion");store.RegisterEnrollment("Bearer "+pendingCode.Code,survives,"127.0.0.1");
store.DeleteEnrollmentCode(pendingCode.Id,pendingCode.Id,"admin");
Check("exhausted code deletion keeps pending status",store.GetEnrollmentStatus(survives.CollectorId,"Bearer "+survives.DeviceToken)?.Status=="pending");
Check("pending status is not approval after code deletion",store.Authenticate("Bearer "+survives.DeviceToken)==null);
store.ApproveEnrollment(survives.CollectorId,new("Survivor","Lab",60,[],store.Read().Revision),"admin");
Check("pending request can still be approved after code deletion",store.Authenticate("Bearer "+survives.DeviceToken)?.Id==survives.CollectorId);
store.DeleteEnrollmentCode(c.Id,c.Id,"admin");
Check("approved identity remains authorized after code deletion",store.Authenticate("Bearer "+rotated.Token)?.Id=="pending");
using(var db=store.Open())Check("code deletion audit and approval history retained",ControlStore.Rows(db,null,"SELECT action FROM control_audit WHERE action='enrollment_code_deleted'").Count==4&&ControlStore.Rows(db,null,"SELECT status FROM enrollments WHERE collector_id='pending'").Count==1);
var transactional=Code();store.RevokeEnrollmentCode(transactional.Id,"admin");
using(var db=store.Open())ControlStore.Run(db,null,"CREATE TRIGGER fail_delete_audit BEFORE INSERT ON control_audit WHEN NEW.action='enrollment_code_deleted' BEGIN SELECT RAISE(ABORT,'test rollback'); END;");
try{store.DeleteEnrollmentCode(transactional.Id,transactional.Id,"admin");throw new Exception("expected audit failure");}catch(Microsoft.Data.Sqlite.SqliteException){}
using(var db=store.Open()){Check("audit failure rolls back deletion",ControlStore.Rows(db,null,"SELECT id FROM enrollment_codes WHERE id=$id",("$id",transactional.Id)).Count==1);ControlStore.Run(db,null,"DROP TRIGGER fail_delete_audit");}
Console.WriteLine($"{checks} enrollment checks passed.");
