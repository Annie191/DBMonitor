using System.Text.Json;
using DBMonitor.Portal;
using Microsoft.AspNetCore.DataProtection;

var root=Path.GetFullPath(Path.Combine(".local","overview-checks",Guid.NewGuid().ToString("N")));
Directory.CreateDirectory(root);
var settings=new PortalSettings(Path.Combine(root,"samples.db"),root,"test","admin","","",210000,[]);
var store=new AlertStore(settings,DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(root,"keys"))));
var checks=new List<string>();
void Check(string name,bool ok){if(!ok)throw new Exception(name);checks.Add(name);Console.WriteLine("PASS "+name);}
JsonElement Overview(string[]? scope=null)=>JsonSerializer.SerializeToElement(store.Overview(scope));
var now=DateTimeOffset.UtcNow;
string Add(string target,string severity,int days,bool resolved=false,bool acknowledged=false,string rule="test")
{
    var id=Guid.NewGuid().ToString();using var db=store.Open();using var cmd=db.CreateCommand();
    cmd.CommandText="INSERT INTO incidents VALUES($id,$id,$target,$target,$rule,$title,$severity,$first,$first,$now,$resolved,$ack,NULL,'sensitive detail must not be projected',1,0)";
    cmd.Parameters.AddWithValue("$rule",rule);
    cmd.Parameters.AddWithValue("$id",id);cmd.Parameters.AddWithValue("$target",target);cmd.Parameters.AddWithValue("$title",target+" "+severity);
    cmd.Parameters.AddWithValue("$severity",severity);cmd.Parameters.AddWithValue("$first",now.AddDays(-days).ToString("O"));cmd.Parameters.AddWithValue("$now",now.ToString("O"));
    cmd.Parameters.AddWithValue("$resolved",resolved?(object)now.ToString("O"):DBNull.Value);cmd.Parameters.AddWithValue("$ack",acknowledged?(object)now.ToString("O"):DBNull.Value);cmd.ExecuteNonQuery();return id;
}
Check("empty overview returns explicit empty attention",Overview().GetProperty("attention").GetArrayLength()==0);
Add("node-a","warning",45);var critical=Add("node-a","critical",1,acknowledged:true);Add("node-a","critical",60,resolved:true);
Add("node-b","warning",2,rule:"connection");Add("resolved-only","critical",3,resolved:true);
for(var i=0;i<70;i++)Add("many-"+i,"warning",1,rule:"blocking");
var all=Overview();var rows=all.GetProperty("attention").EnumerateArray().ToList();var a=rows.Single(r=>r.GetProperty("target_id").GetString()=="node-a");
Check("one row per target with no 50-incident cutoff",rows.Count==72);
Check("resolved-only target excluded",rows.All(r=>r.GetProperty("target_id").GetString()!="resolved-only"));
Check("multiple active incidents merged",a.GetProperty("active_count").GetInt32()==2);
Check("critical representative outranks older warning",a.GetProperty("id").GetString()==critical&&rows[0].GetProperty("target_id").GetString()=="node-a");
Check("old unresolved incidents retained outside recent month",a.GetProperty("active_since").GetDateTimeOffset()==now.AddDays(-45));
Check("acknowledgement does not resolve incident",a.GetProperty("id").GetString()==critical);
Check("target summaries do not expose evidence or freeform detail",!a.TryGetProperty("detail",out _)&&!a.TryGetProperty("evidence",out _)&&!a.TryGetProperty("sql_text",out _));
var scoped=Overview(["node-b"]);
Check("target permission filters entire attention query",scoped.GetProperty("attention").GetArrayLength()==1&&scoped.GetProperty("attention")[0].GetProperty("target_id").GetString()=="node-b");
Check("empty permission scope has no target records",Overview([]).GetProperty("attention").GetArrayLength()==0);
Check("existing counts still agree with active incidents",all.GetProperty("counts").GetProperty("active").GetInt32()==73);
using(var db=store.Open()){using var cmd=db.CreateCommand();cmd.CommandText="UPDATE incidents SET resolved_at=$time WHERE target_id='node-a'";cmd.Parameters.AddWithValue("$time",now.ToString("O"));cmd.ExecuteNonQuery();}
Check("fully recovered target disappears on next read",Overview().GetProperty("attention").EnumerateArray().All(r=>r.GetProperty("target_id").GetString()!="node-a"));
var threadId=Add("mysql","critical",1,rule:"mysql_replication");
var lagId=Add("mysql","warning",1,rule:"mysql_replication_lag");
var oldActiveId=Add("old-active","warning",45,rule:"mysql_replication_lag");
Add("mysql","warning",1,rule:"query");
Add("mysql","warning",1,resolved:true,rule:"mysql_replication_lag");
for(var i=0;i<70;i++)Add("mysql-many-"+i,"warning",1,rule:i%2==0?"mysql_replication":"mysql_replication_lag");
var fullChecks=Overview().GetProperty("activeChecks").EnumerateArray().ToList();
Check("active checks exclude unrelated SQL Server and MySQL rules",fullChecks.All(r=>r.GetProperty("rule_id").GetString() is "mysql_replication" or "mysql_replication_lag"));
var activeChecks=Overview(["mysql"]).GetProperty("activeChecks").EnumerateArray().ToList();
Check("complete active checks include thread and lag for the same target",activeChecks.Count==2&&activeChecks.Any(r=>r.GetProperty("rule_id").GetString()=="mysql_replication")&&activeChecks.Any(r=>r.GetProperty("rule_id").GetString()=="mysql_replication_lag"));
Check("active checks exclude freeform SQL and incident detail",activeChecks.All(r=>!r.TryGetProperty("detail",out _)&&!r.TryGetProperty("evidence",out _)));
Check("active checks obey target scope",Overview(["node-b"]).GetProperty("activeChecks").GetArrayLength()==0&&Overview(["mysql"]).GetProperty("activeChecks").EnumerateArray().All(r=>r.GetProperty("target_id").GetString()=="mysql")&&Overview([]).GetProperty("activeChecks").GetArrayLength()==0);
Check("active checks retain all 73 MySQL records without month or pagination cutoff",fullChecks.Count==73&&fullChecks.Any(r=>r.GetProperty("id").GetString()==oldActiveId)&&fullChecks.Any(r=>r.GetProperty("target_id").GetString()=="mysql-many-69"));
Check("general attention and counts still include other database alerts",Overview().GetProperty("attention").EnumerateArray().Any(r=>r.GetProperty("target_id").GetString()=="node-b")&&Overview(["mysql"]).GetProperty("attention")[0].GetProperty("active_count").GetInt32()==3&&Overview().GetProperty("counts").GetProperty("active").GetInt32()>fullChecks.Count);
using(var db=store.Open()){using var cmd=db.CreateCommand();cmd.CommandText="UPDATE incidents SET resolved_at=$now WHERE id=$lag";cmd.Parameters.AddWithValue("$now",now.ToString("O"));cmd.Parameters.AddWithValue("$lag",lagId);cmd.ExecuteNonQuery();}
Check("resolved lag disappears without hiding active thread",Overview(["mysql"]).GetProperty("activeChecks").GetArrayLength()==1&&Overview(["mysql"]).GetProperty("activeChecks")[0].GetProperty("id").GetString()==threadId);
File.WriteAllText(Path.Combine(root,"results.json"),JsonSerializer.Serialize(new{passed=checks.Count,checks}));
Console.WriteLine($"{checks.Count} overview checks passed. {root}");
