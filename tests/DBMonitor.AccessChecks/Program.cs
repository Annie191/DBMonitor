using System.Security.Cryptography;
using System.Text.Json;
using DBMonitor.Portal;
using DBMonitor.Infrastructure;
using DBMonitor.Contracts;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;

var count=0;
void Check(string name,bool valid){if(!valid)throw new Exception(name);Console.WriteLine("PASS "+name);count++;}
var path=Path.GetFullPath(Path.Combine(".local","access-store-checks",Guid.NewGuid().ToString("N")));Directory.CreateDirectory(path);
var password="Test-"+Convert.ToHexString(RandomNumberGenerator.GetBytes(16));var salt=RandomNumberGenerator.GetBytes(24);
var settings=new PortalSettings(Path.Combine(path,"sample.db"),path,"test","admin",Convert.ToBase64String(Rfc2898DeriveBytes.Pbkdf2(password,salt,210000,HashAlgorithmName.SHA256,32)),Convert.ToBase64String(salt),210000,[new("erp","ERP","erp:1433","instance","ERP"),new("finance","Finance","fin:1433","instance","Finance")]);
AccessStore.Initialize(settings);var provider=DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(path,"keys")));var store=new AccessStore(settings,provider);
JsonElement Json(object value)=>JsonSerializer.SerializeToElement(value,new JsonSerializerOptions(JsonSerializerDefaults.Web));
string Id(object value)=>Json(value).GetProperty("id").GetString()!;
string Token(object value)=>Json(value).GetProperty("token").GetString()!;
var admin=store.Login("admin",password,null,"127.0.0.1","check")!.Value;
string NewUser(string name,AccessBinding[] bindings){var id=Id(store.SaveUser(null,name,name,"","pending",bindings,0,admin.User.Id));var token=Token(store.Activation(id,admin.User.Id));Check("activate "+name,store.Activate(token,password));return id;}
var member=NewUser("member",[new("reader","target",["erp"])]);
var initial=store.Login("member",password,null,"127.0.0.1","check")!.Value;
Check("session survives store reopen",new AccessStore(settings,provider).Session(initial.Session)?.User.Id==member);
var setup=Json(store.BeginMfa(member,password));var seed=setup.GetProperty("secret").GetString()!;
string Totp(string secret){var alphabet="ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";List<byte> bytes=[];int accumulator=0,bits=0;foreach(var ch in secret){accumulator=(accumulator<<5)|alphabet.IndexOf(ch);bits+=5;if(bits>=8){bits-=8;bytes.Add((byte)(accumulator>>bits));}}var step=BitConverter.GetBytes(DateTimeOffset.UtcNow.ToUnixTimeSeconds()/30);if(BitConverter.IsLittleEndian)Array.Reverse(step);var hash=HMACSHA1.HashData(bytes.ToArray(),step);var at=hash[^1]&15;var binary=((hash[at]&127)<<24)|(hash[at+1]<<16)|(hash[at+2]<<8)|hash[at+3];return(binary%1000000).ToString("D6");}
var otp=Totp(seed);var recovery=Json(store.ConfirmMfa(member,otp)).GetProperty("recoveryCodes").EnumerateArray().Select(x=>x.GetString()!).ToArray();
Check("MFA enrollment revokes existing sessions",store.Session(initial.Session) is null);
Check("password alone cannot bypass MFA",store.Login("member",password,null,"127.0.0.1","check") is null);
Check("TOTP used at enrollment cannot replay",store.Login("member",password,otp,"127.0.0.1","check") is null);
var withRecovery=store.Login("member",password,recovery[0],"127.0.0.1","check");Check("recovery code logs in",withRecovery is not null);
Check("recovery code is consumed atomically",store.Login("member",password,recovery[0],"127.0.0.1","check") is null);
var password2=password+"-changed";Check("change password requires current identity",!store.ChangePassword(member,"wrong",password2,recovery[1]));
Check("password change succeeds with MFA",store.ChangePassword(member,password,password2,recovery[1]));
Check("password change revokes old session",store.Session(withRecovery!.Value.Session) is null);
Check("old password rejected",store.Login("member",password,recovery[2],"127.0.0.1","check") is null);
var newLogin=store.Login("member",password2,recovery[2],"127.0.0.1","check");Check("new password and unused recovery work",newLogin is not null);
Check("MFA can be disabled after reauthentication",store.DisableMfa(member,password2,recovery[3]));
Check("MFA removal revokes sessions",store.Session(newLogin!.Value.Session) is null);
for(var n=0;n<8;n++)store.Login("member","wrong",null,"127.0.0.1","check");
Check("repeated failures temporarily lock account",store.Evaluate(member).User.Status=="locked"&&store.Login("member",password2,null,"127.0.0.1","check") is null);
var locked=store.Evaluate(member).User;store.SaveUser(member,locked.Username,locked.Name,locked.Email,"active",locked.Bindings,locked.Version,admin.User.Id);
Check("administrator can unlock account",store.Login("member",password2,null,"127.0.0.1","check") is not null);
var custom=store.SaveRole(null,"Custom reader","resource",["monitor.read"],0,admin.User.Id);
var u=store.Evaluate(member).User;store.SaveUser(member,u.Username,u.Name,u.Email,"active",[new(custom.Id,"target",["erp"])],u.Version,admin.User.Id);
var customSession=store.Login("member",password2,null,"127.0.0.1","check")!.Value;
store.SaveRole(custom.Id,custom.Name,"resource",[],custom.Version,admin.User.Id);
Check("changing a role revokes every affected session",store.Session(customSession.Session) is null&&!store.Evaluate(member).Any("monitor.read"));
var expired=Token(store.Activation(member,admin.User.Id));
using(var db=new SqliteConnection($"Data Source={Path.Combine(path,"auth.db")}")){db.Open();using var command=db.CreateCommand();command.CommandText="UPDATE activation_tokens SET expires_at='2000-01-01T00:00:00.0000000+00:00'";command.ExecuteNonQuery();}
Check("expired activation rejected",!store.Activate(expired,password));
var second=NewUser("second.admin",[new("super","all",[])]);
var before1=store.Evaluate(admin.User.Id).User;var before2=store.Evaluate(second).User;
async Task<bool> Disable(AccessUser user)=>await Task.Run(()=>{try{store.SaveUser(user.Id,user.Username,user.Name,user.Email,"disabled",user.Bindings,user.Version,"concurrent-test");return true;}catch(AccessConflictException){return false;}});
var results=await Task.WhenAll(Disable(before1),Disable(before2));
Check("concurrent removal cannot disable both administrators",results.Count(x=>x)==1&&new[]{admin.User.Id,second}.Count(id=>store.Evaluate(id).User.Status=="active")==1);
var unavailable=false;try{_=new AccessStore(settings with {StateDirectory=Path.Combine(path,"missing")},provider);}catch(InvalidOperationException){unavailable=true;}
Check("missing authentication database fails closed",unavailable);
var control=new ControlStore(Path.Combine(path,"control.db"));var now=DateTimeOffset.UtcNow;
control.AddDiagnostics([
 new(Guid.NewGuid(),now,"agent","error","query_failed","shared-agent","erp","shared-batch",new(){["query"]="blocking",["errorNumber"]="229",["sourceCollector"]="HIDDEN-SOURCE",["reason"]="HIDDEN-REASON"}),
 new(Guid.NewGuid(),now,"agent","error","query_failed","shared-agent","finance","shared-batch",new(){["query"]="databases"}),
 new(Guid.NewGuid(),now,"receiver","info","batch_accepted","shared-agent","","shared-batch",new(){["count"]="2"})]);
var logs=Json(control.Diagnostics(now.AddMinutes(-1),now.AddMinutes(1),null,null,null,null,null,1,["erp"]));
Check("scoped diagnostics filters records and counts",logs.GetProperty("total").GetInt32()==1&&logs.GetProperty("items").GetArrayLength()==1);
Check("scoped diagnostic payload removes shared identifiers",!logs.ToString().Contains("HIDDEN")&&!logs.ToString().Contains("shared-agent")&&!logs.ToString().Contains("shared-batch"));
Check("search cannot infer stripped diagnostic fields",Json(control.Diagnostics(now.AddMinutes(-1),now.AddMinutes(1),null,null,null,null,"HIDDEN-REASON",1,["erp"])).GetProperty("total").GetInt32()==0);
var audit=Json(store.AuditSearch(now.AddHours(-1),DateTimeOffset.UtcNow.AddMinutes(1),null,null,1)).ToString();
Check("audit excludes credentials and MFA secrets",!audit.Contains(password)&&!audit.Contains(seed)&&!audit.Contains(recovery[0])&&!audit.Contains(expired));
Console.WriteLine($"{count} access lifecycle checks passed.");
