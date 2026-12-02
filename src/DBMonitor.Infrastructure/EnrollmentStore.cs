using System.Security.Cryptography;
using DBMonitor.Contracts;
using Microsoft.Data.Sqlite;

namespace DBMonitor.Infrastructure;

public sealed record EnrollmentApproval(string Name,string Environment,int IntervalSeconds,List<string> TargetIds,long Revision);
public sealed partial class ControlStore
{
    static void InitializeEnrollment(SqliteConnection db)=>Run(db,null,"""
        CREATE TABLE IF NOT EXISTS enrollment_codes(id TEXT PRIMARY KEY,name TEXT NOT NULL,hash TEXT NOT NULL UNIQUE,created_at TEXT NOT NULL,expires_at TEXT NOT NULL,max_uses INTEGER NOT NULL,uses INTEGER NOT NULL DEFAULT 0,revoked INTEGER NOT NULL DEFAULT 0,actor TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS enrollments(collector_id TEXT PRIMARY KEY,device_hash TEXT NOT NULL UNIQUE,host TEXT NOT NULL,version TEXT NOT NULL,source_ip TEXT NOT NULL,created_at TEXT NOT NULL,last_seen TEXT NOT NULL,status TEXT NOT NULL,code_id TEXT NOT NULL,expires_at TEXT NOT NULL,reviewed_at TEXT,reviewed_by TEXT,environment TEXT,reason TEXT);
        CREATE INDEX IF NOT EXISTS enrollment_status ON enrollments(status,created_at);
        """);
    static string? Bearer(string header)=>header.StartsWith("Bearer ",StringComparison.Ordinal)&&header.Length is >=39 and <=256?header[7..]:null;
    static void EnrollmentCleanup(SqliteConnection db,SqliteTransaction tx)
    {
        Run(db,tx,"UPDATE enrollments SET status='expired' WHERE status='pending' AND expires_at<=$now; DELETE FROM enrollments WHERE status IN('rejected','expired') AND last_seen<$cutoff; DELETE FROM enrollment_codes WHERE expires_at<$cutoff",("$now",Time(DateTimeOffset.UtcNow)),("$cutoff",Time(DateTimeOffset.UtcNow.AddDays(-90))));
        Run(db,tx,"DELETE FROM collector_engines WHERE collector_id NOT IN (SELECT json_extract(value,'$.id') FROM configuration,json_each(configuration.json,'$.collectors')) AND collector_id NOT IN (SELECT collector_id FROM enrollments WHERE status='pending')");
    }
    static void EnrollmentAudit(SqliteConnection db,SqliteTransaction tx,string actor,string action,string subject)=>Run(db,tx,"INSERT INTO control_audit(time,actor,action,subject,revision) VALUES($now,$actor,$action,$subject,$revision)",("$now",Time(DateTimeOffset.UtcNow)),("$actor",actor),("$action",action),("$subject",subject),("$revision",Read(db,tx).Revision));
    public object CreateEnrollmentCode(string name,int hours,int maxUses,string actor)
    {
        Label(name);if(hours is <1 or >72||maxUses is <1 or >100)throw new ArgumentException("接入码有效期为 1–72 小时，使用次数为 1–100 次。");
        using var db=Open();using var tx=db.BeginTransaction();EnrollmentCleanup(db,tx);
        if(Convert.ToInt64(Rows(db,tx,"SELECT count(*) n FROM enrollment_codes WHERE revoked=0 AND expires_at>$now AND uses<max_uses",("$now",Time(DateTimeOffset.UtcNow)))[0]["n"])>=20||Convert.ToInt64(Rows(db,tx,"SELECT count(*) n FROM enrollment_codes")[0]["n"])>=5000)throw new ArgumentException("接入码数量已达上限，请撤销不再使用的有效码。");
        var id=Guid.NewGuid().ToString("N");var code=Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();var expiresAt=DateTimeOffset.UtcNow.AddHours(hours);
        Run(db,tx,"INSERT INTO enrollment_codes(id,name,hash,created_at,expires_at,max_uses,actor) VALUES($id,$name,$hash,$now,$expires,$max,$actor)",("$id",id),("$name",name),("$hash",Hash(code)),("$now",Time(DateTimeOffset.UtcNow)),("$expires",Time(expiresAt)),("$max",maxUses),("$actor",actor));
        EnrollmentAudit(db,tx,actor,"enrollment_code_created",id);tx.Commit();return new{id,name,code,expiresAt,maxUses};
    }
    public void RevokeEnrollmentCode(string id,string actor)
    {
        using var db=Open();using var tx=db.BeginTransaction();if(Run(db,tx,"UPDATE enrollment_codes SET revoked=1 WHERE id=$id",("$id",id))!=1)throw new ArgumentException("接入码不存在。");
        EnrollmentAudit(db,tx,actor,"enrollment_code_revoked",id);tx.Commit();
    }
    public void DeleteEnrollmentCode(string id,string confirmation,string actor)
    {
        if(!Guid.TryParseExact(id,"N",out _)||!string.Equals(id,confirmation,StringComparison.Ordinal))throw new ArgumentException("接入码删除确认不一致，请刷新后重试。");
        using var db=Open();using var tx=db.BeginTransaction();
        var entry=Rows(db,tx,"SELECT revoked,expires_at,uses,max_uses FROM enrollment_codes WHERE id=$id",("$id",id)).FirstOrDefault();
        if(entry is null)throw new ArgumentException("接入码不存在或已删除，请刷新列表。");
        if(Convert.ToInt64(entry["revoked"])==0&&DateTimeOffset.Parse((string)entry["expires_at"]!)>DateTimeOffset.UtcNow&&Convert.ToInt64(entry["uses"])<Convert.ToInt64(entry["max_uses"]))throw new ArgumentException("此接入码仍可用于登记，请先撤销后再删除。");
        // Requests authenticate with their own device credential; keep their review and runtime identity.
        // As with retention cleanup, a removed code's name is displayed as archived by the overview.
        Run(db,tx,"DELETE FROM enrollment_codes WHERE id=$id",("$id",id));
        EnrollmentAudit(db,tx,actor,"enrollment_code_deleted",id);tx.Commit();
    }
    public object EnrollmentOverview()
    {
        using var db=Open();using var tx=db.BeginTransaction();EnrollmentCleanup(db,tx);
        var requests=Rows(db,tx,"SELECT e.collector_id AS collectorId,e.host,e.version,e.source_ip AS sourceIp,e.created_at AS createdAt,e.last_seen AS lastSeen,CASE WHEN r.id IS NOT NULL THEN 'deleted' ELSE e.status END AS status,e.expires_at AS expiresAt,e.reviewed_at AS reviewedAt,e.reviewed_by AS reviewedBy,e.environment,e.reason,c.name AS codeName FROM enrollments e LEFT JOIN enrollment_codes c ON c.id=e.code_id LEFT JOIN collector_retirements r ON r.id=e.collector_id ORDER BY CASE e.status WHEN 'pending' THEN 0 ELSE 1 END,e.created_at DESC LIMIT 500");
        var codes=Rows(db,tx,"SELECT id,name,created_at AS createdAt,expires_at AS expiresAt,max_uses AS maxUses,uses,revoked,actor FROM enrollment_codes ORDER BY created_at DESC LIMIT 100");
        tx.Commit();return new{requests,codes};
    }
    // The join code authorizes registration only. Device credentials become valid for ingestion in ApproveEnrollment's transaction.
    public EnrollmentStatus? RegisterEnrollment(string authorization,EnrollmentRequest request,string sourceIp)
    {
        var code=Bearer(authorization);if(code is null)return null;
        if(!ValidId(request.CollectorId)||request.DeviceToken is null||request.DeviceToken.Length!=64||!request.DeviceToken.All(Uri.IsHexDigit))throw new ArgumentException("Invalid enrollment identity.");
        Label(request.Host,128);Label(request.Version,64);
        using var db=Open();using var tx=db.BeginTransaction();EnrollmentCleanup(db,tx);
        if(Rows(db,tx,"SELECT id FROM collector_retirements WHERE id=$id",("$id",request.CollectorId)).Count>0)return null;
        var entry=Rows(db,tx,"SELECT * FROM enrollment_codes WHERE hash=$hash",("$hash",Hash(code))).FirstOrDefault();
        if(entry is null)return null;
        var hash=Hash(request.DeviceToken);
        var existing=Rows(db,tx,"SELECT device_hash,status,code_id FROM enrollments WHERE collector_id=$id",("$id",request.CollectorId)).FirstOrDefault();
        if(existing is not null)
        {
            if((string)existing["device_hash"]! !=hash||(string)existing["code_id"]! !=(string)entry["id"]!)return null;
            // Idempotent retry even if the original code has since expired or exhausted its quota.
            tx.Commit();return new(request.CollectorId,(string)existing["status"]!);
        }
        if(Convert.ToInt64(entry["revoked"])!=0||DateTimeOffset.Parse((string)entry["expires_at"]!)<=DateTimeOffset.UtcNow||Convert.ToInt64(entry["uses"])>=Convert.ToInt64(entry["max_uses"]))return null;
        if(Read(db,tx).Collectors.Any(c=>c.Id==request.CollectorId)||Rows(db,tx,"SELECT collector_id FROM enrollments WHERE device_hash=$hash UNION ALL SELECT id FROM collector_tokens WHERE hash=$hash",("$hash",hash)).Count>0)return null;
        if(Convert.ToInt64(Rows(db,tx,"SELECT count(*) n FROM enrollments WHERE status='pending'")[0]["n"])>=100||Convert.ToInt64(Rows(db,tx,"SELECT count(*) n FROM enrollments")[0]["n"])>=5000)throw new ArgumentException("Enrollment queue full.");
        Run(db,tx,"INSERT INTO enrollments(collector_id,device_hash,host,version,source_ip,created_at,last_seen,status,code_id,expires_at) VALUES($id,$hash,$host,$version,$ip,$now,$now,'pending',$code,$expires)",("$id",request.CollectorId),("$hash",hash),("$host",request.Host),("$version",request.Version),("$ip",sourceIp),("$now",Time(DateTimeOffset.UtcNow)),("$code",entry["id"]),("$expires",Time(DateTimeOffset.UtcNow.AddDays(7))));
        Run(db,tx,"UPDATE enrollment_codes SET uses=uses+1 WHERE id=$id",("$id",entry["id"]));EnrollmentAudit(db,tx,"agent:"+request.CollectorId,"enrollment_requested",request.CollectorId);
        tx.Commit();return new(request.CollectorId,"pending");
    }
    public EnrollmentStatus? GetEnrollmentStatus(string id,string authorization)
    {
        var token=Bearer(authorization);if(token is null||!ValidId(id))return null;
        using var db=Open();using var tx=db.BeginTransaction();EnrollmentCleanup(db,tx);
        var entry=Rows(db,tx,"SELECT status FROM enrollments WHERE collector_id=$id AND device_hash=$hash",("$id",id),("$hash",Hash(token))).FirstOrDefault();
        if(entry is null)return null;
        // Only pending liveness is needed for review; terminal states must be eligible for retention cleanup.
        Run(db,tx,"UPDATE enrollments SET last_seen=$now WHERE collector_id=$id AND status='pending'",("$id",id),("$now",Time(DateTimeOffset.UtcNow)));
        tx.Commit();return new(id,(string)entry["status"]!);
    }
    public FleetDocument ApproveEnrollment(string id,EnrollmentApproval approval,string actor)
    {
        Label(approval.Name);Label(approval.Environment);
        if(approval.TargetIds is null||approval.TargetIds.Count>20||approval.TargetIds.Distinct().Count()!=approval.TargetIds.Count)throw new ArgumentException("监控实例选择无效。");
        using var db=Open();using var tx=db.BeginTransaction();EnrollmentCleanup(db,tx);var old=Read(db,tx);
        if(old.Revision!=approval.Revision)throw new ArgumentException("配置已被更新，请刷新后重新审批。");
        var entry=Rows(db,tx,"SELECT device_hash FROM enrollments WHERE collector_id=$id AND status='pending'",("$id",id)).FirstOrDefault();
        if(entry is null||old.Collectors.Any(c=>c.Id==id))throw new ArgumentException("此登记已被处理或已过期，请刷新列表。");
        if(approval.TargetIds.Any(t=>!old.Targets.Any(x=>x.Id==t)))throw new ArgumentException("监控实例不存在。");
        var updatedTargets=old.Targets.Select(t=>approval.TargetIds.Contains(t.Id)?t with{Collectors=[..t.Collectors,id]}:t).ToList();
        // Validate the final bindings, including existing Agents whose capability
        // may have changed. Approval preserves each target's enablement flag.
        foreach(var target in updatedTargets.Where(t=>approval.TargetIds.Contains(t.Id)))
            ValidateMySqlCollectors(db,tx,target with{Enabled=true});
        var doc=old with{Revision=old.Revision+1,Collectors=[..old.Collectors,new(id,approval.Name,true,approval.IntervalSeconds,approval.Environment)],Targets=updatedTargets};
        Save(db,tx,doc,actor,"enrollment_approved",id);
        Run(db,tx,"INSERT INTO collector_tokens VALUES($id,$hash)",("$id",id),("$hash",entry["device_hash"]));
        Run(db,tx,"UPDATE enrollments SET status='approved',reviewed_at=$now,reviewed_by=$actor,environment=$env WHERE collector_id=$id",("$id",id),("$now",Time(DateTimeOffset.UtcNow)),("$actor",actor),("$env",approval.Environment));
        tx.Commit();return doc;
    }
    public void RejectEnrollment(string id,string reason,string actor)
    {
        Label(reason,240);using var db=Open();using var tx=db.BeginTransaction();EnrollmentCleanup(db,tx);
        if(Run(db,tx,"UPDATE enrollments SET status='rejected',reviewed_at=$now,reviewed_by=$actor,reason=$reason WHERE collector_id=$id AND status='pending'",("$id",id),("$now",Time(DateTimeOffset.UtcNow)),("$actor",actor),("$reason",reason))!=1)throw new ArgumentException("此登记已被处理或已过期，请刷新列表。");
        EnrollmentAudit(db,tx,actor,"enrollment_rejected",id);tx.Commit();
    }
}
