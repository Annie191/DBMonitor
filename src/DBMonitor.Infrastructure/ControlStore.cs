using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DBMonitor.Contracts;
using Microsoft.Data.Sqlite;
using DBMonitor.Licensing;

namespace DBMonitor.Infrastructure;

public sealed record ManagedCollector(string Id,string Name,bool Enabled=true,int IntervalSeconds=60,string? Environment=null);
public sealed record ManagedTarget(string Id,string Name,string Environment,string Host,int Port,string Database,string Kind,bool TrustServerCertificate,bool Enabled,List<string> Collectors,string PreferredCollector,string DatabaseType="sqlserver",string? CredentialRef=null)
{
    public SqlTarget Sql()=>new(){Id=Id,Host=Host,Port=Port,Database=Database,Kind=Kind,TrustServerCertificate=TrustServerCertificate,DatabaseType=DatabaseType,CredentialRef=CredentialRef};
}
public sealed record FleetDocument(long Revision,List<ManagedCollector> Collectors,List<ManagedTarget> Targets);
public sealed partial class ControlStore
{
    readonly string path;
    public LicenseStore? Licensing { get; set; }
    public int LicensedInstanceCount()=>Read().Targets.Count(t=>t.Enabled&&t.Kind=="instance");
    public static int LicensedInstanceCount(SqliteConnection db,SqliteTransaction tx)=>Read(db,tx).Targets.Count(t=>t.Enabled&&t.Kind=="instance");
    public ControlStore(string path)
    {
        if(!Path.IsPathFullyQualified(path))throw new ArgumentException("Control database path must be absolute.");
        this.path=path;Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var db=Open();Run(db,null,"""
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS configuration(id INTEGER PRIMARY KEY CHECK(id=1),json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS collector_tokens(id TEXT PRIMARY KEY,hash TEXT NOT NULL UNIQUE);
            CREATE TABLE IF NOT EXISTS collector_retirements(id TEXT PRIMARY KEY,deleted_at TEXT NOT NULL,actor TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS heartbeats(collector_id TEXT PRIMARY KEY,time TEXT NOT NULL,payload TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS collector_engines(collector_id TEXT PRIMARY KEY,observed_at TEXT NOT NULL,engines TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS control_audit(id INTEGER PRIMARY KEY AUTOINCREMENT,time TEXT NOT NULL,actor TEXT NOT NULL,action TEXT NOT NULL,subject TEXT NOT NULL,revision INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS diagnostics(id TEXT PRIMARY KEY,time TEXT NOT NULL,received_at TEXT NOT NULL,component TEXT NOT NULL,level TEXT NOT NULL,code TEXT NOT NULL,collector_id TEXT NOT NULL,target_id TEXT NOT NULL,batch_id TEXT NOT NULL,payload TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS diagnostic_time ON diagnostics(time DESC);
            CREATE INDEX IF NOT EXISTS diagnostic_scope ON diagnostics(collector_id,target_id,time DESC);
            """);
        InitializeEnrollment(db);
    }
    public SqliteConnection Open(){var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=path,DefaultTimeout=10}.ToString());db.Open();return db;}
    public static int Run(SqliteConnection db,SqliteTransaction? tx,string sql,params(string,object?)[] args){using var c=Command(db,tx,sql,args);return c.ExecuteNonQuery();}
    public static SqliteCommand Command(SqliteConnection db,SqliteTransaction? tx,string sql,params(string,object?)[] args){var c=db.CreateCommand();c.Transaction=tx;c.CommandText=sql;foreach(var(k,v)in args)c.Parameters.AddWithValue(k,v??DBNull.Value);return c;}
    public static List<Dictionary<string,object?>> Rows(SqliteConnection db,SqliteTransaction? tx,string sql,params(string,object?)[] args){using var c=Command(db,tx,sql,args);using var r=c.ExecuteReader();List<Dictionary<string,object?>> rows=[];while(r.Read()){var row=new Dictionary<string,object?>();for(var i=0;i<r.FieldCount;i++)row[r.GetName(i)]=r.IsDBNull(i)?null:r.GetValue(i);rows.Add(row);}return rows;}
    static string Time(DateTimeOffset time)=>time.ToUniversalTime().ToString("O");
    static FleetDocument Read(SqliteConnection db,SqliteTransaction? tx)=>Rows(db,tx,"SELECT json FROM configuration WHERE id=1").FirstOrDefault() is { } row?JsonSerializer.Deserialize<FleetDocument>((string)row["json"]!,Wire.Json)!:new(0,[],[]);
    public FleetDocument Read(){using var db=Open();return Read(db,null);}
    public static bool ValidId(string? id)=>id is not null&&Regex.IsMatch(id,"^[a-z0-9][a-z0-9-]{0,79}$");
    static void Label(string? text,int max=120){if(string.IsNullOrWhiteSpace(text)||text.Length>max||text.Any(char.IsControl))throw new ArgumentException("名称不能为空、过长或包含控制字符。");}
    public static void Validate(FleetDocument doc)
    {
        if(doc.Collectors.Count>100||doc.Targets.Count>200||doc.Collectors.Select(c=>c.Id).Distinct().Count()!=doc.Collectors.Count||doc.Targets.Select(t=>t.Id).Distinct().Count()!=doc.Targets.Count)throw new ArgumentException("采集器或对象数量超限 / ID 重复。");
        foreach(var c in doc.Collectors){if(!ValidId(c.Id)||c.IntervalSeconds is <15 or >120)throw new ArgumentException("采集器 ID 或采样间隔无效（15–120 秒）。");Label(c.Name);if(c.Environment is not null)Label(c.Environment);}
        foreach(var t in doc.Targets)
        {
            if(!ValidId(t.Id)||t.Collectors is null||t.Collectors.Count is <1 or >4||t.Collectors.Distinct().Count()!=t.Collectors.Count||t.Collectors.Any(id=>!doc.Collectors.Any(c=>c.Id==id))||!t.Collectors.Contains(t.PreferredCollector))throw new ArgumentException("对象需要绑定 1–4 个采集器，并从中选择首选来源。");
            Label(t.Name);Label(t.Environment);Label(t.Database,128);t.Sql().Validate();
        }
        if(doc.Collectors.Any(c=>doc.Targets.Count(t=>t.Enabled&&t.Collectors.Contains(c.Id))>20))throw new ArgumentException("每个采集器最多启用 20 个监控对象。");
    }
    void Save(SqliteConnection db,SqliteTransaction tx,FleetDocument doc,string actor,string action,string subject,bool retiringUnboundCollector=false)
    {
        // Removing a verified, unbound identity must remain possible after license expiry.
        if(Licensing is not null&&!retiringUnboundCollector){
            var old=Read(db,tx);var status=Licensing.Status(db,tx,old.Targets.Count(t=>t.Enabled&&t.Kind=="instance"));
            // Always permit an exact target disable so an expired trial can fit a smaller license.
            var reducing=doc.Collectors.SequenceEqual(old.Collectors)&&doc.Targets.Count==old.Targets.Count&&doc.Targets.All(t=>old.Targets.Any(o=>o.Id==t.Id&&(!t.Enabled||o.Enabled)&&JsonSerializer.Serialize(t with{Enabled=o.Enabled},Wire.Json)==JsonSerializer.Serialize(o,Wire.Json)));
            if(!status.Allowed&&!reducing)throw LicenseFormat.Error("LICENSE_"+status.State.ToUpperInvariant(),status.Reason);
            if(doc.Targets.Count(t=>t.Enabled&&t.Kind=="instance")>status.MaxInstances&&!reducing)throw LicenseFormat.Error("LICENSE_LIMIT","实例数量超过产品授权额度。");
        }
        Validate(doc);Run(db,tx,"INSERT INTO configuration VALUES(1,$json) ON CONFLICT(id) DO UPDATE SET json=excluded.json",("$json",JsonSerializer.Serialize(doc,Wire.Json)));
        Run(db,tx,"INSERT INTO control_audit(time,actor,action,subject,revision) VALUES($time,$actor,$action,$subject,$revision)",("$time",Time(DateTimeOffset.UtcNow)),("$actor",actor),("$action",action),("$subject",subject),("$revision",doc.Revision));
    }
    public (FleetDocument Document,string? Token) SaveCollector(ManagedCollector collector,long revision,bool rotate,string actor)
    {
        using var db=Open();using var tx=db.BeginTransaction();var old=Read(db,tx);if(old.Revision!=revision)throw new ArgumentException("配置已被更新，请刷新后重试。");
        if(Rows(db,tx,"SELECT id FROM collector_retirements WHERE id=$id",("$id",collector.Id)).Count>0)throw new ArgumentException("此代理标识已删除，不能复用；请用新的安装身份重新接入。");
        var exists=old.Collectors.Any(c=>c.Id==collector.Id);var token=!exists||rotate?Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant():null;
        if(!exists&&Rows(db,tx,"SELECT collector_id FROM enrollments WHERE collector_id=$id",("$id",collector.Id)).Count>0)throw new ArgumentException("此标识已有自动登记记录，请通过待审批列表处理。");
        if(exists&&collector.Environment is null)collector=collector with{Environment=old.Collectors.Single(c=>c.Id==collector.Id).Environment};
        var doc=old with{Revision=old.Revision+1,Collectors=old.Collectors.Where(c=>c.Id!=collector.Id).Append(collector).ToList()};
        Save(db,tx,doc,actor,token is null?"collector_updated":"collector_registered_or_token_rotated",collector.Id);
        if(token is not null)Run(db,tx,"INSERT INTO collector_tokens VALUES($id,$hash) ON CONFLICT(id) DO UPDATE SET hash=excluded.hash",("$id",collector.Id),("$hash",Hash(token)));
        tx.Commit();return(doc,token);
    }
    public FleetDocument DeleteCollector(string id,long revision,string confirmation,string actor)
    {
        if(!ValidId(id)||confirmation!=id)throw new ArgumentException("请填写准确的代理标识以确认删除。");
        using var db=Open();using var tx=db.BeginTransaction();var old=Read(db,tx);
        if(old.Revision!=revision)throw new ArgumentException("配置已被更新，请返回列表刷新后重新确认删除。");
        if(!old.Collectors.Any(c=>c.Id==id))throw new ArgumentException("代理不存在或已删除，请刷新列表。");
        var bound=old.Targets.Where(t=>t.Collectors.Contains(id)).ToList();
        if(bound.Count>0)throw new ArgumentException("此代理仍绑定监控对象，请先调整负责采集的代理和首选代理："+string.Join("、",bound.Select(t=>t.Name+"（"+t.Id+"）")));
        var doc=old with{Revision=old.Revision+1,Collectors=old.Collectors.Where(c=>c.Id!=id).ToList()};
        Save(db,tx,doc,actor,"collector_deleted",id,retiringUnboundCollector:true);
        Run(db,tx,"INSERT INTO collector_retirements VALUES($id,$time,$actor); DELETE FROM collector_tokens WHERE id=$id; DELETE FROM heartbeats WHERE collector_id=$id; DELETE FROM collector_engines WHERE collector_id=$id; UPDATE enrollments SET status='rejected',last_seen=$time,reviewed_at=$time,reviewed_by=$actor,reason='管理员已删除此代理；重新接入需使用新安装身份。' WHERE collector_id=$id",
            ("$id",id),("$time",Time(DateTimeOffset.UtcNow)),("$actor",actor));
        tx.Commit();return doc;
    }
    public FleetDocument SaveTarget(ManagedTarget target,long revision,string actor)
    {
        using var db=Open();using var tx=db.BeginTransaction();var old=Read(db,tx);if(old.Revision!=revision)throw new ArgumentException("配置已被更新，请刷新后重试。");
        if(old.Targets.FirstOrDefault(t=>t.Id==target.Id) is {} existing&&existing.DatabaseType!=target.DatabaseType)throw new ArgumentException("更换数据库类型请创建新监控标识，避免混用历史数据。");
        var doc=old with{Revision=old.Revision+1,Targets=old.Targets.Where(t=>t.Id!=target.Id).Append(target).ToList()};
        Validate(doc);ValidateMySqlCollectors(db,tx,target);
        Save(db,tx,doc,actor,"target_updated",target.Id);tx.Commit();return doc;
    }
    public static string Hash(string token)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();
    public ManagedCollector? Authenticate(string authorization)
    {
        if(!authorization.StartsWith("Bearer ",StringComparison.Ordinal)||authorization.Length is <39 or >256)return null;
        using var db=Open();var id=Rows(db,null,"SELECT id FROM collector_tokens WHERE hash=$hash",("$hash",Hash(authorization[7..]))).FirstOrDefault()?["id"] as string;
        return Read(db,null).Collectors.FirstOrDefault(c=>c.Id==id);
    }
    public AgentAssignment Assignment(string id,bool includeMySql=true)
        =>Assignment(id,includeMySql?["sqlserver","mysql"]:["sqlserver"]);
    public AgentAssignment Assignment(string id,IReadOnlyCollection<string> engines)
        =>CreateAssignment(Read(),id,engines);
    AgentAssignment CreateAssignment(FleetDocument doc,string id,IReadOnlyCollection<string> engines)
    {
        var collector=doc.Collectors.Single(c=>c.Id==id);var license=Licensing?.Status(doc.Targets.Count(t=>t.Enabled&&t.Kind=="instance"));return new(doc.Revision,collector.Enabled,collector.IntervalSeconds,collector.Enabled?doc.Targets.Where(t=>t.Enabled&&t.Collectors.Contains(id)&&engines.Contains(t.DatabaseType)).Select(t=>t.Sql()).ToList():[],license is null?null:new(license.State,license.Allowed,license.Reason,license.ExpiresAtUtc,license.Version),SamplingVersion:1,DatabaseLogVersion:1);
    }
    public void Heartbeat(string collector,AgentHeartbeat heartbeat)
    {
        Label(heartbeat.Host,128);Label(heartbeat.Version,64);if(heartbeat.Revision<0||heartbeat.Queued<0||heartbeat.Queued>100000||heartbeat.Sampling is {Valid:false})throw new ArgumentException("Invalid heartbeat.");
        using var db=Open();Run(db,null,"INSERT INTO heartbeats SELECT $id,$time,$json WHERE NOT EXISTS(SELECT 1 FROM collector_retirements WHERE id=$id) ON CONFLICT(collector_id) DO UPDATE SET time=excluded.time,payload=excluded.payload",("$id",collector),("$time",Time(DateTimeOffset.UtcNow)),("$json",JsonSerializer.Serialize(heartbeat,Wire.Json)));
    }
    public object Heartbeats(){using var db=Open();return Rows(db,null,"SELECT collector_id,time,payload FROM heartbeats").Select(r=>new{collectorId=r["collector_id"],time=r["time"],data=JsonSerializer.Deserialize<AgentHeartbeat>((string)r["payload"]!,Wire.Json)}).ToList();}
    public void AddDiagnostics(IEnumerable<DiagnosticEvent> events)
    {
        using var db=Open();using var tx=db.BeginTransaction();foreach(var e in events){if(!e.Valid())throw new ArgumentException("Invalid diagnostic event.");Run(db,tx,"INSERT OR IGNORE INTO diagnostics VALUES($id,$time,$received,$component,$level,$code,$collector,$target,$batch,$payload)",("$id",e.Id.ToString()),("$time",Time(e.Time)),("$received",Time(DateTimeOffset.UtcNow)),("$component",e.Component),("$level",e.Level),("$code",e.Code),("$collector",e.CollectorId),("$target",e.TargetId),("$batch",e.BatchId),("$payload",JsonSerializer.Serialize(e,Wire.Json)));}tx.Commit();
    }
    public object Diagnostics(DateTimeOffset from,DateTimeOffset to,string? level,string? component,string? collector,string? target,string? search,int page=1,string[]? allowedTargets=null)
    {
        if(to<=from||to-from>TimeSpan.FromDays(14)||from<DateTimeOffset.UtcNow.AddDays(-15)||to>DateTimeOffset.UtcNow.AddDays(1)||page is <1 or >250||new[]{level,component,collector,target,search}.Any(x=>x?.Length>100))throw new ArgumentException("日志查询最多 14 天，筛选条件无效。");
        using var db=Open();const string where=" WHERE time>=$from AND time<$to AND ($level='' OR level=$level) AND ($component='' OR component=$component) AND ($collector='' OR ($allowed IS NULL AND (collector_id=$collector OR json_extract(payload,'$.fields.sourceCollector')=$collector))) AND ($target='' OR target_id=$target) AND ($search='' OR instr(lower(CASE WHEN $allowed IS NULL THEN payload ELSE code||' '||target_id||' '||COALESCE(json_extract(payload,'$.fields.query'),'')||' '||COALESCE(json_extract(payload,'$.fields.errorNumber'),'') END),lower($search))>0) AND ($allowed IS NULL OR target_id IN(SELECT value FROM json_each($allowed)))";
        (string,object?)[] args=[("$from",Time(from)),("$to",Time(to)),("$level",level??""),("$component",component??""),("$collector",collector??""),("$target",target??""),("$search",search??""),("$allowed",allowedTargets is null?null:JsonSerializer.Serialize(allowedTargets))];
        return new{page,pageSize=200,total=Rows(db,null,"SELECT COUNT(*) n FROM diagnostics"+where,args)[0]["n"],items=Rows(db,null,"SELECT payload FROM diagnostics"+where+" ORDER BY time DESC,id DESC LIMIT 200 OFFSET $offset",[..args,("$offset",(page-1)*200)]).Select(r=>JsonSerializer.Deserialize<DiagnosticEvent>((string)r["payload"]!,Wire.Json)!).Select(e=>allowedTargets is null?e:e with{CollectorId="",BatchId="",Fields=e.Fields.Where(f=>f.Key is "query" or "errorType" or "errorNumber" or "httpStatus" or "durationMs" or "count").ToDictionary(f=>f.Key,f=>f.Value)}),retentionDays=14};
    }
    public void Cleanup(){using var db=Open();Run(db,null,"DELETE FROM diagnostics WHERE time<$cutoff OR id NOT IN(SELECT id FROM diagnostics ORDER BY time DESC,id DESC LIMIT 50000);DELETE FROM control_audit WHERE time<$audit",("$cutoff",Time(DateTimeOffset.UtcNow.AddDays(-14))),("$audit",Time(DateTimeOffset.UtcNow.AddDays(-90))));}
}
