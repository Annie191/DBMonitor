using DBMonitor.Contracts;
using System.Globalization;

namespace DBMonitor.Portal;

public sealed record BackupPolicy
{
    public string TargetId { get; init; } = "";
    public string Endpoint { get; init; } = "";
    public long Version { get; init; }
    public bool Enabled { get; init; }
    public bool IncludeSystemDatabases { get; init; }
    public double FullHours { get; init; } = 168;
    public double FullGraceHours { get; init; } = 24;
    public double DiffHours { get; init; } = 24;
    public double DiffGraceHours { get; init; } = 2;
    public double LogMinutes { get; init; } = 30;
    public double LogGraceMinutes { get; init; } = 30;
    public double MaxRunMinutes { get; init; } = 240;
    public List<string> ExcludedDatabases { get; init; } = [];
    public List<string> JobIds { get; init; } = [];
    public void Validate()
    {
        if(ExcludedDatabases is null||JobIds is null||ExcludedDatabases.Count>100||JobIds.Count>100||
            ExcludedDatabases.Any(n=>string.IsNullOrWhiteSpace(n)||n.Length>128)||JobIds.Any(id=>!Guid.TryParse(id,out _))||
            JobIds.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=JobIds.Count||Version<0)
            throw new ArgumentException("备份策略的数据库排除列表或作业标识无效。");
        foreach(var number in new[]{FullHours,FullGraceHours,DiffHours,DiffGraceHours,LogMinutes,LogGraceMinutes,MaxRunMinutes})
            if(!double.IsFinite(number)||number<0||number>8760)throw new ArgumentException("备份计划及宽限时间必须是 0–8760 范围内的有限数值。");
        if(MaxRunMinutes<1)throw new ArgumentException("运行时长阈值至少为 1 分钟；备份频率设为 0 表示不检查该类型。");
    }
}
public sealed record BackupAge(string State,double? AgeMinutes,string? FinishedLocal,string? SourceTargetId,bool? CopyOnly,bool? Bad,string? BackupType=null);
public sealed record BackupDatabase(string Name,int Id,string RecoveryModel,string? AgDatabaseId,bool CoverageComplete,bool Monitored,BackupAge Full,BackupAge Differential,BackupAge Log);
public sealed record BackupQueryCoverage(string Name,string Status,DateTimeOffset? ObservedAt);
public sealed record BackupView(string TargetId,DateTimeOffset GeneratedAt,BackupPolicy Policy,bool CanManage,bool ScopeLimited,
    IReadOnlyList<BackupDatabase> Databases,IReadOnlyList<Dictionary<string,object?>> Jobs,IReadOnlyList<Dictionary<string,object?>> Running,
    IReadOnlyList<Dictionary<string,object?>> RecentBackups,IReadOnlyList<BackupQueryCoverage> Coverage,bool? AgentRunning,bool JobHistoryLimited=false,bool PolicyNeedsReview=false);

public static class BackupEvaluation
{
    public static readonly string[] QueryNames=["backup_inventory","backup_history","backup_jobs","backup_running"];
    public static string? Text(Dictionary<string,object?> row,string key)=>AlertEngine.Text(row,key);
    public static double? Number(Dictionary<string,object?> row,string key)=>AlertEngine.Number(row,key);
    public static bool True(Dictionary<string,object?> row,string key)=>AlertEngine.True(row,key);
    public static bool Fresh(TargetSnapshot? target,DateTimeOffset now)=>target is {Connected:true}&&(now-target.ObservedAt).TotalSeconds is >=-30 and <=180;
    public static QueryResult? Query(TargetSnapshot? target,string name,DateTimeOffset now)
    {
        var q=target?.Queries.FirstOrDefault(q=>q.Name==name);
        return Fresh(target,now)&&q is not null&&SamplingIntervals.Usable(target!,q)?q:null;
    }
    public static List<Dictionary<string,object?>> Project(IEnumerable<Dictionary<string,object?>> rows,string fields)
    {
        var allowed=fields.Split(' ').ToHashSet();
        return rows.Select(r=>{
            var clean=r.Where(p=>allowed.Contains(p.Key)).ToDictionary(p=>p.Key,p=>p.Value);
            if(clean.TryGetValue("job_id",out var value)&&Guid.TryParse(value?.ToString(),out var id))clean["job_id"]=id.ToString();
            return clean;
        }).ToList();
    }
    public static BackupView View(PortalTarget expected,IReadOnlyList<PortalTarget> allExpected,IReadOnlyList<TargetSnapshot> samples,BackupPolicy policy,DateTimeOffset now,bool canManage=false,bool limited=false)
    {
        var target=samples.FirstOrDefault(t=>t.Id==expected.Id&&t.Endpoint.Equals(expected.Endpoint,StringComparison.OrdinalIgnoreCase));
        var inventory=Query(target,"backup_inventory",now);
        var databases=new List<BackupDatabase>();
        foreach(var row in inventory?.Rows??[])
        {
            var name=Text(row,"database_name");if(string.IsNullOrEmpty(name))continue;
            var id=(int)(Number(row,"database_id")??0);var group=Text(row,"ag_group_id");var groupDb=Text(row,"ag_database_id");
            var monitored=policy.Enabled&&policy.Endpoint.Equals(expected.Endpoint,StringComparison.OrdinalIgnoreCase)&&(policy.IncludeSystemDatabases||id>4)&&!policy.ExcludedDatabases.Contains(name,StringComparer.OrdinalIgnoreCase)&&Text(row,"state_desc")=="ONLINE";
            var peers=new List<(TargetSnapshot Target,QueryResult Query,Dictionary<string,object?> Row)>();
            if(target is not null&&inventory is not null)peers.Add((target,inventory,row));
            if(!string.IsNullOrEmpty(group)&&!string.IsNullOrEmpty(groupDb))
                foreach(var other in samples.Where(t=>t.Id!=target?.Id&&t.Kind=="instance"))
                {
                    var peerExpected=allExpected.FirstOrDefault(e=>e.Id==other.Id&&e.Endpoint.Equals(other.Endpoint,StringComparison.OrdinalIgnoreCase));
                    if(peerExpected is null||peerExpected.Environment!=expected.Environment)continue;
                    var q=Query(other,"backup_inventory",now);if(q is null)continue;
                    var match=q.Rows.FirstOrDefault(r=>Text(r,"ag_group_id")==group&&Text(r,"ag_database_id")==groupDb&&Text(r,"family_guid")==Text(row,"family_guid"));
                    if(match is not null)peers.Add((other,q,match));
                }
            // Duplicate target entries for one physical instance cannot establish replica coverage.
            string Identity(TargetSnapshot t)=>AlertEngine.Rows(t,"identity")?.Select(r=>Text(r,"server_name")).FirstOrDefault(s=>!string.IsNullOrEmpty(s))??t.Endpoint;
            var required=string.IsNullOrEmpty(group)?1:(int)(Number(row,"ag_replica_count")??0);
            var complete=required>0&&peers.Select(p=>Identity(p.Target)).Distinct(StringComparer.OrdinalIgnoreCase).Count()>=required;
            BackupAge Age(string prefix,double minutes,bool applicable)
            {
                if(!applicable)return new("not_applicable",null,null,null,null,null);
                var evidence=peers.Where(p=>!string.IsNullOrEmpty(Text(p.Row,"family_guid"))).Select(p=>new{p.Target,p.Query,p.Row,Age=Number(p.Row,prefix+"_age_seconds")+Math.Max(0,(now-(p.Query.ObservedAt??p.Target.ObservedAt)).TotalSeconds)})
                    .Where(p=>p.Age is >=0).OrderBy(p=>p.Age).FirstOrDefault();
                var clockValid=!peers.Any(p=>Number(p.Row,prefix+"_age_seconds") is <0);
                var bad=evidence is not null&&evidence.Age<=minutes*60?false:complete&&clockValid?(bool?)true:null;
                var status=evidence is not null&&bad==false?"ok":!complete||!clockValid?"unknown":evidence is null?"missing":"overdue";
                return new(monitored&&minutes>0?status:"disabled",evidence?.Age/60,evidence is null?null:Text(evidence.Row,prefix+"_finish_local"),evidence?.Target.Id,prefix=="full"&&evidence is not null?True(evidence.Row,"full_copy_only"):null,monitored&&minutes>0?bad:null,prefix=="diff"&&evidence is not null?Text(evidence.Row,"diff_backup_type"):null);
            }
            var familyKnown=!string.IsNullOrEmpty(Text(row,"family_guid"));
            if(!familyKnown)complete=false;
            databases.Add(new(name,id,Text(row,"recovery_model_desc")??"UNKNOWN",groupDb,complete,monitored,
                Age("full",policy.FullHours==0?0:(policy.FullHours+policy.FullGraceHours)*60,true),
                Age("diff",policy.DiffHours==0?0:(policy.DiffHours+policy.DiffGraceHours)*60,id!=1),
                Age("log",policy.LogMinutes==0?0:policy.LogMinutes+policy.LogGraceMinutes,Text(row,"recovery_model_desc") is "FULL" or "BULK_LOGGED")));
        }
        var jobs=Query(target,"backup_jobs",now);var service=jobs?.Rows.FirstOrDefault(r=>Text(r,"row_kind")=="service");
        var coverage=QueryNames.Select(name=>{var raw=target?.Queries.FirstOrDefault(q=>q.Name==name);return new BackupQueryCoverage(name,raw is null?"not_collected":Query(target,name,now) is null?(raw.Status=="ok"?"stale":raw.Status):"ok",raw?.ObservedAt);}).ToList();
        return new(expected.Id,now,policy,canManage,limited,databases,
            Project(jobs?.Rows.Where(r=>Text(r,"row_kind")=="job")??[],"job_id job_name enabled is_candidate last_run_id last_run_status last_run_date last_run_time last_run_duration sql_message_id is_running running_seconds started_local next_run_date next_run_time total_jobs"),
            Project(Query(target,"backup_running",now)?.Rows??[],"session_id database_id database_name command status percent_complete total_elapsed_time estimated_completion_time wait_type wait_time"),
            Project(Query(target,"backup_history",now)?.Rows??[],"backup_set_id database_name backup_type started_local finished_local duration_seconds backup_size compressed_backup_size is_copy_only is_damaged has_backup_checksums history_limited"),coverage,service is null?null:True(service,"agent_running"),service is not null&&True(service,"history_limited"),policy.Version>0&&!policy.Endpoint.Equals(expected.Endpoint,StringComparison.OrdinalIgnoreCase));
    }
    public static List<AlertSignal> Signals(BackupView view,TargetSnapshot? target,HashSet<string> newFailedJobs)
    {
        var list=new List<AlertSignal>();var p=view.Policy;
        if(!p.Enabled||target is null||!p.Endpoint.Equals(target.Endpoint,StringComparison.OrdinalIgnoreCase))return list;
        void Add(string rule,string scope,bool? bad,double? value,string detail,string query)
        {
            var stamp=Query(target,query,view.GeneratedAt)?.ObservedAt??view.GeneratedAt;
            list.Add(new(rule,target.Id,target.Id,bad,value,detail,ObservedAt:stamp,Scope:scope));
        }
        foreach(var db in view.Databases)
            foreach(var (rule,label,age) in new[]{("backup_full","全量",db.Full),("backup_diff","差异",db.Differential),("backup_log","日志",db.Log)})
                if(db.Monitored)Add(rule,db.Name,age.Bad,age.AgeMinutes,$"数据库 {db.Name}：{label}备份{(age.State=="missing"?"未找到成功记录":age.State=="overdue"?$"已超过计划和宽限，距最近完成 {age.AgeMinutes:F1} 分钟":age.Bad==false?"在计划和宽限范围内":"状态未知或未启用该类型检查")}。依据各已接入副本的 msdb 记录，不等于恢复演练通过。","backup_inventory");
        var jobsAvailable=view.Coverage.Any(c=>c.Name=="backup_jobs"&&c.Status=="ok");
        foreach(var id in p.JobIds)
        {
            var job=view.Jobs.FirstOrDefault(j=>string.Equals(Text(j,"job_id"),id,StringComparison.OrdinalIgnoreCase));
            var name=job is null?id:Text(job,"job_name")??id;var status=job is null?null:Number(job,"last_run_status");
            bool? failed=job is null?null:status is 0 or 3||newFailedJobs.Contains(id)?true:status==1?false:null;
            var failureRun=newFailedJobs.Contains(id)?Query(target,"backup_jobs",view.GeneratedAt)?.Rows
                .Where(r=>Text(r,"row_kind")=="run"&&string.Equals(Text(r,"job_id"),id,StringComparison.OrdinalIgnoreCase)&&Number(r,"run_status") is 0 or 3)
                .OrderByDescending(r=>Number(r,"instance_id")).FirstOrDefault():null;
            var messageRow=failureRun??job;
            Add("backup_job_failed",id,failed,failureRun is null?status:Number(failureRun,"run_status"),$"备份作业 {name}：{(newFailedJobs.Contains(id)?"本轮新采集的运行结果中存在失败或取消":status is 0 or 3?"最近运行失败或被取消":status==1?"最近运行成功":"尚无可确认的运行结果")}；SQL 消息号 { (messageRow is null?null:Text(messageRow,"sql_message_id"))??"未知"}。作业成功不等于所有数据库都有合格备份。","backup_jobs");
            var seconds=job is null?null:Number(job,"running_seconds");
            Add("backup_job_slow",id,job is null?null:True(job,"is_running")?seconds is null?null:seconds>=p.MaxRunMinutes*60:false,seconds,$"备份作业 {name}：{(seconds is null?"当前未确认正在运行":$"已运行 {seconds/60:F1} 分钟，阈值 {p.MaxRunMinutes:F1} 分钟")}。","backup_jobs");
            Add("backup_job_disabled",id,!jobsAvailable?null:job is null?true:!True(job,"enabled"),null,$"已选择的备份作业 {name}：{(job is null?"未在完整作业清单中找到":True(job,"enabled")?"已启用":"已禁用")}。","backup_jobs");
        }
        if(p.JobIds.Count>0)Add("backup_agent", "service",view.AgentRunning is null?null:!view.AgentRunning,null,view.AgentRunning==true?"SQL Server Agent 服务正在运行。":"SQL Server Agent 服务未运行或当前版本未安装此服务。","backup_jobs");
        var runningAvailable=view.Coverage.Any(c=>c.Name=="backup_running"&&c.Status=="ok");
        var includedRuns=view.Running.Where(r=>(p.IncludeSystemDatabases||Number(r,"database_id")>4)&&!p.ExcludedDatabases.Contains(Text(r,"database_name")??"",StringComparer.OrdinalIgnoreCase)).ToList();
        var longest=includedRuns.Select(r=>Number(r,"total_elapsed_time")/1000).Where(n=>n.HasValue).DefaultIfEmpty(0).Max();
        // Excluding a currently running backup must not fabricate recovery of an existing incident.
        bool? slow=runningAvailable?longest>=p.MaxRunMinutes*60?true:includedRuns.Count==view.Running.Count?false:null:null;
        Add("backup_slow","requests",slow,longest,$"纳入策略的备份请求最长运行 {longest/60:F1} 分钟，阈值 {p.MaxRunMinutes:F1} 分钟；可在备份页面查看进度和等待类型。","backup_running");
        return list;
    }
}
