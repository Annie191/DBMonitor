using System.Text.Json;
using DBMonitor.Contracts;
using DBMonitor.Portal;
using Microsoft.AspNetCore.DataProtection;

var checks=0;void Check(string name,bool valid){if(!valid)throw new Exception(name);Console.WriteLine("PASS "+name);checks++;}
var sql="SELECT [Bob's column], @p FROM dbo.T WHERE secret=N'hide''me' AND n=1; -- hidden-comment\n/* nested /* secret */ comment */ SELECT \"hidden literal\"";
var clean=SqlTextPrivacy.Sanitize(sql);
Check("quoted strings and nested comments removed; identifiers retained",!clean.Contains("hide")&&!clean.Contains("comment")&&clean.Contains("[Bob's column]")&&clean.Contains("@p")&&clean.Contains("n=1"));
Check("unterminated literal is not leaked",!SqlTextPrivacy.Sanitize("SELECT 'private").Contains("private"));
Check("SQL length bounded and sanitation idempotent",SqlTextPrivacy.Sanitize(new string('x',5000)).Length==1024&&SqlTextPrivacy.Sanitize(clean)==clean);
var path=Path.GetFullPath(Path.Combine(".local","context-checks",Guid.NewGuid().ToString("N")));Directory.CreateDirectory(path);
var settings=new PortalSettings(Path.Combine(path,"unused.db"),path,"test","test","","",210000,[new("node","Node","local","instance")]);
var provider=DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(path,"keys")));var store=new AlertStore(settings,provider);
var time=DateTimeOffset.UtcNow.AddMinutes(-10);
var row=new Dictionary<string,object?>{["session_id"]=51,["database_name"]="DBTEST",["host_name"]="client-1",["login_name"]="domain\\tester",["sql_text"]="UPDATE dbo.T SET value='private-value' WHERE Id=1",["sql_source"]="current_statement",["is_blocker"]=1,["secret"]="must not persist"};
TargetSnapshot Target(DateTimeOffset at)=>new("node","local","instance",true,at,1,null,[new("session_context","ok",null,[row])]);
var context=EvidenceFactory.For("blocking",Target(time),null);
Check("blocking context carries client user and SQL shape",context.Count==1&&context[0].Sessions[0]["login_name"]?.ToString()=="domain\\tester"&&!context[0].Sessions[0].ContainsKey("secret")&&!context[0].Sessions[0]["sql_text"]!.ToString()!.Contains("private-value"));
Check("I/O context is explicitly correlation only",EvidenceFactory.For("write_latency",Target(time),null).Single().Kind=="concurrent");
store.Apply([new("blocking","node","Node",true,20,"blocked",context)],time,false);
var list=JsonSerializer.SerializeToElement(store.Search(time.AddMinutes(-1),DateTimeOffset.UtcNow,null,null,null,null,null,1));var id=list.GetProperty("items")[0].GetProperty("id").GetString()!;
JsonElement Detail()=>JsonSerializer.SerializeToElement(store.Detail(id));
store.Apply([new("blocking","node","Node",true,20,"blocked",context)],time.AddSeconds(60),false);
Check("same context is deduplicated",Detail().GetProperty("evidence").GetArrayLength()==1);
store.Apply([new("blocking","node","Node",false,0,"normal")],time.AddSeconds(120),false);
Check("recovery retains captured SQL context",Detail().GetProperty("evidence").GetArrayLength()==1&&Detail().GetProperty("incident").GetProperty("resolved_at").ValueKind==JsonValueKind.String);
var reopened=new AlertStore(settings,provider);Check("evidence survives restart",JsonSerializer.SerializeToElement(reopened.Detail(id)).GetProperty("evidence").GetArrayLength()==1);
// A closed deadlock incident can be supplemented only with matching target/time events.
store.Apply([new("deadlock","node","Node",true,1,"deadlock")],time,false);
store.Apply([new("deadlock","node","Node",false,0,"normal")],time.AddSeconds(60),false);
store.Apply([new("deadlock","node","Node",false,0,"normal")],time.AddSeconds(120),false);
Dictionary<string,object?> Report(DateTimeOffset at,char key)=>new(){["event_id"]=new string(key,64),["event_time"]=at.ToString("O"),["session_id"]=51,["is_victim"]=true,["sql_text"]="UPDATE dbo.T SET value='private-value'"};
var t=Target(time.AddSeconds(180)) with {Queries=[new("deadlock_reports","ok",null,[Report(time.AddSeconds(30),'A'),Report(time.AddSeconds(-30),'B'),Report(time.AddSeconds(150),'C')])]};
var batch=new SampleBatch(1,Guid.NewGuid(),"test","live",t.ObservedAt,[t]);store.Apply([],t.ObservedAt,false,contextBatch:batch);store.Apply([],t.ObservedAt.AddSeconds(1),false,contextBatch:batch);
var records=JsonSerializer.SerializeToElement(store.Search(time.AddMinutes(-1),DateTimeOffset.UtcNow,null,null,null,"deadlock",null,1));var deadId=records.GetProperty("items")[0].GetProperty("id").GetString()!;
var deadDetail=JsonSerializer.SerializeToElement(store.Detail(deadId));
Check("legacy incident without trusted counter window stays unassociated",deadDetail.GetProperty("evidence").GetArrayLength()==0);
Check("live deadlock captures pre-trigger interval event",EvidenceFactory.For("deadlock",t,Target(time)).Count==2);
var signal=new AlertSignal("blocking","node","Node",true,20,"blocked",context);
for(int i=0;i<40;i++){var at=time.AddSeconds(130+i);store.Apply([signal with {Evidence=[context[0] with {Key="sequence/"+i,ObservedAt=at}]}],at,false);}
var newer=JsonSerializer.SerializeToElement(store.Search(time.AddMinutes(-1),DateTimeOffset.UtcNow,"active",null,null,"blocking",null,1));var newId=newer.GetProperty("items")[0].GetProperty("id").GetString()!;
var limited=JsonSerializer.SerializeToElement(store.Detail(newId)).GetProperty("evidence");
Check("per-incident cap preserves first snapshot",limited.GetArrayLength()==30&&limited.EnumerateArray().Any(e=>e.GetProperty("Key").GetString()=="sequence/0"));
store.Cleanup(DateTimeOffset.UtcNow.AddDays(91));
using(var db=store.Open()){using var cmd=db.CreateCommand();cmd.CommandText="SELECT COUNT(*) FROM incident_evidence WHERE incident_id=$id";cmd.Parameters.AddWithValue("$id",id);Check("recovered evidence expires with incident",Convert.ToInt32(cmd.ExecuteScalar())==0);cmd.Parameters[0].Value=newId;Check("active incident evidence retained",Convert.ToInt32(cmd.ExecuteScalar())==30);}
Console.WriteLine($"{checks} context checks passed. External messages sent: 0.");
