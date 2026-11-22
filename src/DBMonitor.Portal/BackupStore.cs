using DBMonitor.Contracts;
using System.Security.Cryptography;
using System.Text;

namespace DBMonitor.Portal;

public sealed partial class AlertStore
{
    public BackupPolicy BackupPolicy(string target)
    {
        using var db=Open();var saved=Read(db,null,"SELECT config FROM backup_policies WHERE target_id=$target",("$target",target)).FirstOrDefault();
        return saved is null?new(){TargetId=target}:AlertJson.Read<BackupPolicy>((string)saved["config"]!);
    }
    public List<BackupPolicy> BackupPolicies()
    {
        using var db=Open();return Read(db,null,"SELECT config FROM backup_policies").Select(r=>AlertJson.Read<BackupPolicy>((string)r["config"]!)).ToList();
    }
    public BackupPolicy SaveBackupPolicy(BackupPolicy policy,string actor)
    {
        policy.Validate();var target=portalSettings.ActiveTargets.FirstOrDefault(t=>t.Id==policy.TargetId&&t.Kind=="instance")??throw new ArgumentException("监控实例不存在。");
        using var db=Open();using var tx=db.BeginTransaction();
        var old=Read(db,tx,"SELECT config FROM backup_policies WHERE target_id=$target",("$target",target.Id)).FirstOrDefault();
        var version=old is null?0:AlertJson.Read<BackupPolicy>((string)old["config"]!).Version;
        if(version!=policy.Version)throw new AccessConflictException("备份策略已被其他管理员更新，请重新加载后修改。");
        var next=policy with{Endpoint=target.Endpoint,Version=version+1,JobIds=policy.JobIds.Select(id=>Guid.Parse(id).ToString()).ToList(),ExcludedDatabases=policy.ExcludedDatabases.Distinct(StringComparer.OrdinalIgnoreCase).ToList()};
        Run(db,tx,"INSERT INTO backup_policies VALUES($target,$config) ON CONFLICT(target_id) DO UPDATE SET config=excluded.config",("$target",target.Id),("$config",AlertJson.Write(next)));
        foreach(var row in Read(db,tx,"SELECT config FROM conditions WHERE key LIKE $prefix",("$prefix",target.Id+"/backup_%")))
        {
            var condition=AlertJson.Read<AlertCondition>((string)row["config"]!);
            if(condition.TargetId!=target.Id||!condition.RuleId.StartsWith("backup_",StringComparison.Ordinal))continue;
            var reset=condition with{BadCount=0,GoodCount=0,FirstBad=condition.IncidentId is null?null:condition.FirstBad};
            Run(db,tx,"UPDATE conditions SET config=$json WHERE key=$key",("$json",AlertJson.Write(reset)),("$key",condition.Key));
        }
        Audit(db,tx,actor,"backup_policy_updated",target.Id);tx.Commit();return next;
    }
    sealed record BackupImportState(string Observation,string Identity,string[] NewFailedJobs,long HighWatermark=0);
    public HashSet<string> ImportBackupRuns(TargetSnapshot target,DateTimeOffset now)
    {
        var query=BackupEvaluation.Query(target,"backup_jobs",now);
        if(query is null)return new(StringComparer.OrdinalIgnoreCase);
        var stamp=AlertJson.Time(query.ObservedAt??target.ObservedAt);
        var identity=target.Endpoint+"/"+(AlertEngine.Rows(target,"identity")?.Select(r=>BackupEvaluation.Text(r,"server_name")).FirstOrDefault()??"");
        using var db=Open();using var tx=db.BeginTransaction();
        var saved=Read(db,tx,"SELECT config FROM backup_import WHERE target_id=$target",("$target",target.Id)).FirstOrDefault();
        var old=saved is null?null:AlertJson.Read<BackupImportState>((string)saved["config"]!);
        if(old?.Identity==identity&&string.CompareOrdinal(stamp,old.Observation)<=0)
            return new(stamp==old.Observation?old.NewFailedJobs:[],StringComparer.OrdinalIgnoreCase);
        var failed=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var watermark=old?.Identity==identity?old.HighWatermark:0;
        foreach(var row in query.Rows.Where(r=>BackupEvaluation.Text(r,"row_kind")=="run"))
        {
            var job=BackupEvaluation.Text(row,"job_id");if(!Guid.TryParse(job,out var jobId))continue;
            job=jobId.ToString();
            var clean=BackupEvaluation.Project([row],"job_id job_name instance_id run_status run_date run_time run_duration sql_message_id")[0];
            var key=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity+"/"+job+"/"+BackupEvaluation.Text(row,"instance_id")+"/"+BackupEvaluation.Text(row,"run_date")+"/"+BackupEvaluation.Text(row,"run_time"))));
            var inserted=Run(db,tx,"INSERT OR IGNORE INTO backup_runs VALUES($target,$key,$job,$time,$config)",("$target",target.Id),("$key",key),("$job",job),("$time",AlertJson.Time(now)),("$config",AlertJson.Write(clean)));
            var runId=(long)(BackupEvaluation.Number(row,"instance_id")??0);
            if(inserted>0&&old?.Identity==identity&&runId>old.HighWatermark&&BackupEvaluation.Number(row,"run_status") is 0 or 3)failed.Add(job);
            watermark=Math.Max(watermark,runId);
        }
        Run(db,tx,"INSERT INTO backup_import VALUES($target,$config) ON CONFLICT(target_id) DO UPDATE SET config=excluded.config",("$target",target.Id),("$config",AlertJson.Write(new BackupImportState(stamp,identity,failed.ToArray(),watermark))));
        tx.Commit();return failed;
    }
    public object BackupRunHistory(string target,string? job,int days,int page,bool selectedOnly=true)
    {
        if(days is <1 or >90||page is <1 or >2000||job is not null&&!Guid.TryParse(job,out _))throw new ArgumentException("历史范围为 1–90 天，作业标识或页码无效。");
        using var db=Open();var since=AlertJson.Time(DateTimeOffset.UtcNow.AddDays(-days));
        var where="target_id=$target AND recorded_at >= $since"+(job is null?"":" AND job_id=$job");
        var ids=BackupPolicy(target).JobIds;
        if(selectedOnly)where+=" AND job_id IN (SELECT value FROM json_each($selected))";
        var args=new (string,object?)[]{("$target",target),("$since",since),("$job",job is null?null:Guid.Parse(job).ToString()),("$offset",(page-1)*50),("$selected",AlertJson.Write(ids))};
        var total=Convert.ToInt64(Read(db,null,"SELECT COUNT(*) n FROM backup_runs WHERE "+where,args)[0]["n"]);
        var items=Read(db,null,"SELECT recorded_at,config FROM backup_runs WHERE "+where+" ORDER BY recorded_at DESC,json_extract(config,'$.instance_id') DESC LIMIT 50 OFFSET $offset",args)
            .Select(r=>new{recordedAt=r["recorded_at"],data=AlertJson.Read<Dictionary<string,object?>>((string)r["config"]!)}).ToList();
        return new{targetId=target,days,page,pageSize=50,total,items,retentionDays=90,maximumStoredRows=100000,timeBasis="Portal 接收时间；作业日期/时间为 SQL Server 本地时间"};
    }
    public void CleanupBackupRuns(DateTimeOffset now)
    {
        using var db=Open();using var tx=db.BeginTransaction();
        Run(db,tx,"DELETE FROM backup_runs WHERE recorded_at<$cutoff",("$cutoff",AlertJson.Time(now.AddDays(-90))));
        Run(db,tx,"DELETE FROM backup_runs WHERE rowid IN (SELECT rowid FROM backup_runs ORDER BY recorded_at DESC,rowid DESC LIMIT -1 OFFSET 100000)");
        tx.Commit();
    }
}
