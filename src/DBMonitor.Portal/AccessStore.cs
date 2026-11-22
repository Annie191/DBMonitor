using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using static DBMonitor.Portal.AlertStore;

namespace DBMonitor.Portal;

public sealed partial class AccessStore
{
    readonly PortalSettings settings;
    readonly string connectionString;
    readonly IDataProtector protector;
    readonly object scopeLock=new();
    string? scopeStamp;
    const int Iterations=600000;
    public AccessStore(PortalSettings settings,IDataProtectionProvider protection)
    {
        this.settings=settings;
        var path=Path.Combine(settings.StateDirectory,"auth.db");
        if(!File.Exists(path))throw new InvalidOperationException("认证库未初始化。请在服务器本机显式运行 --initialize-access；不会回退到旧账号配置。");
        connectionString=new SqliteConnectionStringBuilder{DataSource=path,Mode=SqliteOpenMode.ReadWrite,DefaultTimeout=10,ForeignKeys=true}.ToString();
        protector=protection.CreateProtector("DBMonitor.LocalIdentity.Mfa.v1");
        using var db=Open();
        if(Read(db,null,"SELECT value FROM auth_meta WHERE key='schema'").SingleOrDefault()?["value"] as string!="1")throw new InvalidOperationException("认证库版本无效。");
        using(var tx=db.BeginTransaction()){
            if(Read(db,tx,"SELECT value FROM auth_meta WHERE key='license_permission'").Count==0){
                var super=Roles(db,tx).Single(r=>r.Id=="super");
                Run(db,tx,"UPDATE roles SET permissions=$p,version=version+1 WHERE id='super' AND builtin=1",("$p",AlertJson.Write(super.Permissions.Append("license.manage").Distinct().ToArray())));
                Run(db,tx,"INSERT INTO auth_meta VALUES('license_permission','1')");
                Audit(db,tx,"migration","license_permission_added","super","success","产品授权管理默认仅授予超级管理员");
            }
            tx.Commit();
        }
        SyncTargets();
    }
    public static void Initialize(PortalSettings settings)
    {
        if(string.IsNullOrWhiteSpace(settings.Username)||settings.PasswordIterations<210000||Convert.FromBase64String(settings.PasswordHash).Length!=32||Convert.FromBase64String(settings.PasswordSalt).Length<16)throw new ArgumentException("初始化需要原管理员的有效密码散列配置。");
        var marker=Path.Combine(settings.StateDirectory,"access.initialized");
        if(File.Exists(marker))throw new InvalidOperationException("已经完成初始化；恢复认证库请使用备份，不能重新导入旧管理员。");
        var path=Path.Combine(settings.StateDirectory,"auth.db");
        using(var reserve=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None)){}
        using var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=path,ForeignKeys=true}.ToString());db.Open();
        Run(db,null,"""
            PRAGMA journal_mode=WAL;
            CREATE TABLE auth_meta(key TEXT PRIMARY KEY,value TEXT NOT NULL);
            CREATE TABLE users(id TEXT PRIMARY KEY,username TEXT NOT NULL UNIQUE,name TEXT NOT NULL,email TEXT NOT NULL,status TEXT NOT NULL,hash TEXT,salt TEXT,iterations INTEGER NOT NULL,version INTEGER NOT NULL DEFAULT 1,auth_version INTEGER NOT NULL DEFAULT 1,failures INTEGER NOT NULL DEFAULT 0,locked_until TEXT,last_login TEXT,mfa TEXT,mfa_pending TEXT,mfa_pending_until TEXT,mfa_step INTEGER NOT NULL DEFAULT -1);
            CREATE TABLE roles(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE,type TEXT NOT NULL,builtin INTEGER NOT NULL,permissions TEXT NOT NULL,version INTEGER NOT NULL DEFAULT 1);
            CREATE TABLE bindings(user_id TEXT PRIMARY KEY REFERENCES users(id),payload TEXT NOT NULL);
            CREATE TABLE environments(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE);
            CREATE TABLE access_targets(id TEXT PRIMARY KEY,name TEXT NOT NULL,environment_id TEXT NOT NULL REFERENCES environments(id),enabled INTEGER NOT NULL);
            CREATE TABLE sessions(hash TEXT PRIMARY KEY,user_id TEXT NOT NULL REFERENCES users(id),version INTEGER NOT NULL,created_at TEXT NOT NULL,expires_at TEXT NOT NULL,ip TEXT NOT NULL,agent TEXT NOT NULL);
            CREATE TABLE activation_tokens(hash TEXT PRIMARY KEY,user_id TEXT NOT NULL REFERENCES users(id),expires_at TEXT NOT NULL);
            CREATE TABLE recovery_codes(hash TEXT PRIMARY KEY,user_id TEXT NOT NULL REFERENCES users(id));
            CREATE TABLE security_audit(id TEXT PRIMARY KEY,time TEXT NOT NULL,actor TEXT NOT NULL,action TEXT NOT NULL,subject TEXT NOT NULL,result TEXT NOT NULL,detail TEXT NOT NULL);
            CREATE INDEX audit_time ON security_audit(time DESC);
            CREATE INDEX user_sessions ON sessions(user_id);
            CREATE TABLE external_identities(provider TEXT NOT NULL,subject TEXT NOT NULL,user_id TEXT NOT NULL REFERENCES users(id),PRIMARY KEY(provider,subject));
            """);
        using var tx=db.BeginTransaction();
        var id=Guid.NewGuid().ToString();
        foreach(var r in AccessCatalog.Defaults())Run(db,tx,"INSERT INTO roles VALUES($id,$name,$type,1,$permissions,1)",("$id",r.Id),("$name",r.Name),("$type",r.Type),("$permissions",AlertJson.Write(r.Permissions)));
        Run(db,tx,"INSERT INTO users(id,username,name,email,status,hash,salt,iterations) VALUES($id,$username,'平台管理员','','active',$hash,$salt,$iterations)",("$id",id),("$username",LoginName(settings.Username)),("$hash",settings.PasswordHash),("$salt",settings.PasswordSalt),("$iterations",settings.PasswordIterations));
        Run(db,tx,"INSERT INTO bindings VALUES($id,$payload)",("$id",id),("$payload",AlertJson.Write(new[]{new AccessBinding("super","all",[])})));
        Run(db,tx,"INSERT INTO auth_meta VALUES('schema','1')");
        Audit(db,tx,"local-bootstrap","access_initialized",id,"success","导入原管理员；旧 Cookie 不再有效");
        tx.Commit();File.WriteAllText(marker,"Initialized; restore auth.db from backup if unavailable.\n");
    }
    SqliteConnection Open(){var db=new SqliteConnection(connectionString);db.Open();return db;}
    static string Time(DateTimeOffset value)=>value.ToUniversalTime().ToString("O");
    static string Now=>Time(DateTimeOffset.UtcNow);
    static string Hash(string value)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    static string Token()=>Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    static string LoginName(string value)=>value.Trim().ToLowerInvariant();
    static string Text(Dictionary<string,object?> row,string key)=>(string?)row.GetValueOrDefault(key)??"";
    static long Number(Dictionary<string,object?> row,string key)=>Convert.ToInt64(row.GetValueOrDefault(key)??0);
    static void Audit(SqliteConnection db,SqliteTransaction? tx,string actor,string action,string subject,string result,string detail)=>Run(db,tx,"INSERT INTO security_audit VALUES($id,$time,$actor,$action,$subject,$result,$detail)",("$id",Guid.NewGuid().ToString()),("$time",Now),("$actor",actor),("$action",action),("$subject",subject),("$result",result),("$detail",detail));
    public void Audit(string actor,string action,string subject,string result="success",string detail=""){using var db=Open();using var tx=db.BeginTransaction();Audit(db,tx,actor,action,subject,result,detail);Run(db,tx,"DELETE FROM security_audit WHERE time<$before",("$before",Time(DateTimeOffset.UtcNow.AddDays(-180))));tx.Commit();}
    static AccessRole Role(Dictionary<string,object?> r)=>new(Text(r,"id"),Text(r,"name"),Text(r,"type"),Number(r,"builtin")==1,AlertJson.Read<string[]>(Text(r,"permissions")),Number(r,"version"));
    static AccessRole[] Roles(SqliteConnection db,SqliteTransaction? tx=null)=>Read(db,tx,"SELECT * FROM roles ORDER BY builtin DESC,rowid").Select(Role).ToArray();
    static AccessBinding[] Bindings(SqliteConnection db,SqliteTransaction? tx,string id)=>AlertJson.Read<AccessBinding[]>((string)Read(db,tx,"SELECT payload FROM bindings WHERE user_id=$id",("$id",id)).Single()["payload"]!);
    static AccessUser User(SqliteConnection db,SqliteTransaction? tx,Dictionary<string,object?> r)=>new(Text(r,"id"),Text(r,"username"),Text(r,"name"),Text(r,"email"),Text(r,"status")=="active"&&DateTimeOffset.TryParse(Text(r,"locked_until"),out var until)&&until>DateTimeOffset.UtcNow?"locked":Text(r,"status"),r["mfa"] is string,r["last_login"] as string,Number(r,"version"),Bindings(db,tx,Text(r,"id")),r["hash"] is string);
    static Dictionary<string,object?> UserRow(SqliteConnection db,SqliteTransaction? tx,string id)=>Read(db,tx,"SELECT * FROM users WHERE id=$id",("$id",id)).FirstOrDefault()??throw new ArgumentException("用户不存在。");
    static AccessTarget[] Targets(SqliteConnection db,SqliteTransaction? tx=null)=>Read(db,tx,"SELECT * FROM access_targets ORDER BY name").Select(r=>new AccessTarget(Text(r,"id"),Text(r,"name"),Text(r,"environment_id"),Number(r,"enabled")==1)).ToArray();
    public void SyncTargets()
    {
        lock(scopeLock){
            var targets=settings.ActiveTargets;var stamp=AlertJson.Write(targets);
            if(stamp==scopeStamp)return;
            using var db=Open();using var tx=db.BeginTransaction();Run(db,tx,"UPDATE access_targets SET enabled=0");
            foreach(var target in targets){
                var name=target.Environment;
                var environment=Read(db,tx,"SELECT id FROM environments WHERE name=$name",("$name",name)).FirstOrDefault()?["id"] as string;
                if(environment is null){environment=Guid.NewGuid().ToString();Run(db,tx,"INSERT INTO environments VALUES($id,$name)",("$id",environment),("$name",name));}
                Run(db,tx,"INSERT INTO access_targets VALUES($id,$name,$environment,1) ON CONFLICT(id) DO UPDATE SET name=excluded.name,environment_id=excluded.environment_id,enabled=1",("$id",target.Id),("$name",target.Name),("$environment",environment));
            }
            tx.Commit();scopeStamp=stamp;
        }
    }
    public object Directory(){SyncTargets();using var db=Open();using var tx=db.BeginTransaction();return new{users=Read(db,tx,"SELECT * FROM users ORDER BY username").Select(r=>User(db,tx,r)).ToArray(),roles=Roles(db,tx),environments=Read(db,tx,"SELECT * FROM environments ORDER BY name").Select(r=>new AccessEnvironment(Text(r,"id"),Text(r,"name"))).ToArray(),targets=Targets(db,tx),permissions=AccessCatalog.Permissions,dependencies=AccessCatalog.Dependencies};}
    public AccessContext? Session(string token)
    {
        if(token.Length!=64)return null;SyncTargets();using var db=Open();using var tx=db.BeginTransaction();
        var row=Read(db,tx,"SELECT u.* FROM users u JOIN sessions s ON s.user_id=u.id WHERE s.hash=$hash AND s.expires_at>$now AND s.version=u.auth_version AND u.status='active'",("$hash",Hash(token)),("$now",Now)).FirstOrDefault();
        if(row is null)return null;return new(User(db,tx,row),Roles(db,tx),Targets(db,tx));
    }
    public AccessContext Evaluate(string userId){SyncTargets();using var db=Open();using var tx=db.BeginTransaction();return new(User(db,tx,UserRow(db,tx,userId)),Roles(db,tx),Targets(db,tx));}
    static void ValidateBindings(SqliteConnection db,SqliteTransaction tx,AccessBinding[] bindings)
    {
        if(bindings is null||bindings.Length>30)throw new ArgumentException("最多分配 30 条授权。");
        var roles=Roles(db,tx);var targets=Targets(db,tx);var envs=Read(db,tx,"SELECT id FROM environments").Select(r=>Text(r,"id")).ToHashSet();
        foreach(var b in bindings){
            var role=roles.FirstOrDefault(r=>r.Id==b?.Role)??throw new ArgumentException("角色不存在。");
            if(b!.Scope is not ("all" or "environment" or "target")||b.Members is null||b.Members.Length>500||b.Members.Distinct().Count()!=b.Members.Length||role.Type=="platform"&&b.Scope!="all"||b.Scope=="all"&&b.Members.Length!=0||b.Scope!="all"&&b.Members.Length==0)throw new ArgumentException("每条授权必须包含有效的角色与范围。");
            if(b.Scope=="environment"&&b.Members.Any(id=>!envs.Contains(id))||b.Scope=="target"&&b.Members.Any(id=>!targets.Any(t=>t.Id==id)))throw new ArgumentException("授权范围不存在。");
        }
    }
    static bool Super(AccessBinding[] bindings)=>bindings.Any(b=>b.Role=="super"&&b.Scope=="all");
    static void ProtectSuper(SqliteConnection db,SqliteTransaction tx,string id,string status,AccessBinding[] bindings)
    {
        if(status=="active"&&Super(bindings))return;
        if(!Super(Bindings(db,tx,id)))return;
        var other=Read(db,tx,"SELECT id FROM users WHERE id<>$id AND status='active' AND hash IS NOT NULL AND (locked_until IS NULL OR locked_until<=$now)",("$id",id),("$now",Now)).Any(r=>Super(Bindings(db,tx,Text(r,"id"))));
        if(!other)throw new AccessConflictException("不能停用或降权最后一个已激活的超级管理员。");
    }
    static void Version(Dictionary<string,object?> row,long version){if(Number(row,"version")!=version)throw new AccessConflictException("记录已被修改，请刷新后重试。");}
    static void Revoke(SqliteConnection db,SqliteTransaction tx,string id){Run(db,tx,"UPDATE users SET auth_version=auth_version+1 WHERE id=$id",("$id",id));Run(db,tx,"DELETE FROM sessions WHERE user_id=$id",("$id",id));}
    public object SaveUser(string? id,string username,string name,string email,string status,AccessBinding[] bindings,long version,string actor)
    {
        username=LoginName(username??"");name=(name??"").Trim();email=(email??"").Trim();
        if(!Regex.IsMatch(username,"^[a-z0-9._-]{3,64}$")||name.Length is <1 or >60||email.Length>254||email.Length>0&&!System.Net.Mail.MailAddress.TryCreate(email,out _))throw new ArgumentException("请检查登录名、姓名和邮箱格式。");
        using var db=Open();using var tx=db.BeginTransaction();ValidateBindings(db,tx,bindings);
        if(Read(db,tx,"SELECT id FROM users WHERE username=$name AND id<>$id",("$name",username),("$id",id??"")).Count>0)throw new AccessConflictException("登录名已存在，已停用账号的名称也不能复用。");
        var created=id is null;string before="";
        if(created){
            if(Read(db,tx,"SELECT count(*) n FROM users").Select(r=>Number(r,"n")).Single()>=2000)throw new ArgumentException("当前版本最多支持 2000 个用户。");
            id=Guid.NewGuid().ToString();status="pending";
            Run(db,tx,"INSERT INTO users(id,username,name,email,status,iterations) VALUES($id,$username,$name,$email,'pending',$iterations)",("$id",id),("$username",username),("$name",name),("$email",email),("$iterations",Iterations));
        }else{
            var row=UserRow(db,tx,id!);Version(row,version);if(username!=Text(row,"username"))throw new ArgumentException("登录名不可更改。");
            if(status is not ("active" or "disabled" or "pending")||row["hash"] is null&&status=="active"||row["hash"] is not null&&status=="pending")throw new ArgumentException("待激活用户需要先设置密码。");
            ProtectSuper(db,tx,id!,status,bindings);before=AlertJson.Write(Bindings(db,tx,id!));
            Run(db,tx,"UPDATE users SET name=$name,email=$email,status=$status,version=version+1,failures=0,locked_until=NULL WHERE id=$id",("$id",id),("$name",name),("$email",email),("$status",status));Revoke(db,tx,id!);
        }
        Run(db,tx,"INSERT INTO bindings VALUES($id,$bindings) ON CONFLICT(user_id) DO UPDATE SET payload=excluded.payload",("$id",id),("$bindings",AlertJson.Write(bindings)));
        Audit(db,tx,actor,created?"user_created":"user_updated",id!,"success",$"{username}；状态 {status}；原授权 {before}；新授权 {AlertJson.Write(bindings)}");
        tx.Commit();return new{id,created};
    }
    public AccessRole SaveRole(string? id,string name,string type,string[] permissions,long version,string actor)
    {
        name=(name??"").Trim();if(name.Length is <1 or >40||type is not ("resource" or "platform")||permissions is null||permissions.Length>AccessCatalog.Permissions.Length||permissions.Distinct().Count()!=permissions.Length||permissions.Any(p=>!AccessCatalog.Permissions.Any(a=>a.Id==p&&(type=="platform"||a.Type=="resource"))))throw new ArgumentException("角色名称、类型或权限无效。");
        if(permissions.Any(p=>AccessCatalog.Dependencies.TryGetValue(p,out var required)&&required.Any(r=>!permissions.Contains(r))))throw new ArgumentException("请选择此操作依赖的查看权限。");
        using var db=Open();using var tx=db.BeginTransaction();var existing=Roles(db,tx).FirstOrDefault(r=>r.Id==id);
        if(id is not null&&(existing is null||existing.BuiltIn||existing.Type!=type))throw new ArgumentException("内置角色不可修改，自定义角色不可变更类型。");
        if(existing is not null&&existing.Version!=version)throw new AccessConflictException("角色已被修改，请刷新。");
        if(Roles(db,tx).Any(r=>r.Name==name&&r.Id!=id))throw new AccessConflictException("角色名称已存在。");
        id??=Guid.NewGuid().ToString();var role=new AccessRole(id,name,type,false,permissions,(existing?.Version??0)+1);
        Run(db,tx,"INSERT INTO roles VALUES($id,$name,$type,0,$permissions,$version) ON CONFLICT(id) DO UPDATE SET name=excluded.name,permissions=excluded.permissions,version=excluded.version",("$id",id),("$name",name),("$type",type),("$permissions",AlertJson.Write(permissions)),("$version",role.Version));
        foreach(var u in Read(db,tx,"SELECT id FROM users"))if(Bindings(db,tx,Text(u,"id")).Any(b=>b.Role==id))Revoke(db,tx,Text(u,"id"));
        Audit(db,tx,actor,"role_updated",id,"success",$"{name}；原权限 {AlertJson.Write(existing?.Permissions??[])}；新权限 {AlertJson.Write(permissions)}");tx.Commit();return role;
    }
    public object AuditSearch(DateTimeOffset from,DateTimeOffset to,string? search,string? result,int page)
    {
        if(to<=from||to-from>TimeSpan.FromDays(181)||page is <1 or >10000||search?.Length>100||result is not (null or "" or "success" or "denied"))throw new ArgumentException("审计查询范围无效，最多 180 天。");
        using var db=Open();const string where=" WHERE time>=$from AND time<$to AND ($search='' OR instr(lower(actor||' '||action||' '||subject||' '||detail),lower($search))>0) AND ($result='' OR result=$result)";
        (string,object?)[] args=[("$from",Time(from)),("$to",Time(to)),("$search",search??""),("$result",result??"")];
        return new{page,pageSize=50,total=Read(db,null,"SELECT count(*) n FROM security_audit"+where,args).Single()["n"],items=Read(db,null,"SELECT * FROM security_audit"+where+" ORDER BY time DESC,id DESC LIMIT 50 OFFSET $offset",[..args,("$offset",(page-1)*50)])};
    }
}
