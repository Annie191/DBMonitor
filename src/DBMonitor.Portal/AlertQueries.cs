namespace DBMonitor.Portal;

public sealed partial class AlertStore
{
    public object Overview(string[]? allowedTargets=null)
    {
        using var db = Open();
        const string scope=" WHERE ($allowed IS NULL OR target_id IN(SELECT value FROM json_each($allowed)))";
        var allowed=allowedTargets is null?null:AlertJson.Write(allowedTargets);
        // One representative incident per target, without a recent-month or 50-row cutoff.
        var attention=Read(db,null,"""
            WITH active AS (
                SELECT id,target_id,title,rule_id,severity,
                    COUNT(*) OVER(PARTITION BY target_id) active_count,
                    MIN(first_seen) OVER(PARTITION BY target_id) active_since,
                    ROW_NUMBER() OVER(PARTITION BY target_id ORDER BY CASE WHEN severity='critical' THEN 0 ELSE 1 END,first_seen,id) priority
                FROM incidents WHERE resolved_at IS NULL
                    AND ($allowed IS NULL OR target_id IN(SELECT value FROM json_each($allowed)))
            )
            SELECT id,target_id,title,rule_id,severity,active_count,active_since FROM active WHERE priority=1
            ORDER BY CASE WHEN severity='critical' THEN 0 ELSE 1 END,active_since,target_id
            """,("$allowed",allowed));
        // Individual current checks consume only MySQL replication rules. Keep
        // all unresolved matches; general summaries above cover every rule.
        var activeChecks=Read(db,null,"""
            SELECT id,target_id,title,rule_id,severity,first_seen,triggered_at,last_seen
            FROM incidents
            WHERE resolved_at IS NULL
                AND rule_id IN ('mysql_replication','mysql_replication_lag')
                AND ($allowed IS NULL OR target_id IN(SELECT value FROM json_each($allowed)))
            ORDER BY CASE WHEN severity='critical' THEN 0 ELSE 1 END,first_seen,id
            """,("$allowed",allowed));
        return new { retentionDays=RetentionDays,coverageStart=Meta("coverage_start"),engineTick=Meta("engine_tick"),engineError=Meta("engine_error"),smsAdapter="https-gateway",
            configuredTargets=portalSettings.ActiveTargets.Where(t=>allowedTargets is null||allowedTargets.Contains(t.Id)),
            counts=Read(db,null,"SELECT COUNT(*) total,SUM(CASE WHEN resolved_at IS NULL THEN 1 ELSE 0 END) active,SUM(CASE WHEN resolved_at IS NULL AND severity='critical' THEN 1 ELSE 0 END) critical FROM incidents"+scope,("$allowed",allowed)).Single(),
            targets=Read(db,null,"SELECT DISTINCT target_id,target_name FROM incidents"+scope+" ORDER BY target_name",("$allowed",allowed)),attention,activeChecks };
    }
    public object Search(DateTimeOffset from, DateTimeOffset to, string? status, string? severity, string? target, string? rule, string? search, int page,string[]? allowedTargets=null)
    {
        if (to <= from || to - from > TimeSpan.FromDays(92) || from < DateTimeOffset.UtcNow.AddDays(-RetentionDays - 1) || to > DateTimeOffset.UtcNow.AddDays(1) || page is < 1 or > 10000 || status is not (null or "" or "active" or "resolved") || severity is not (null or "" or "critical" or "warning") || search?.Length > 100 || target?.Length > 80 || rule?.Length > 40) throw new ArgumentException("查询范围或筛选条件无效，最多查询最近 90 天。");
        using var db = Open();
        const string where = " WHERE triggered_at<$to AND (resolved_at IS NULL OR resolved_at>=$from) AND ($status='' OR ($status='active' AND resolved_at IS NULL) OR ($status='resolved' AND resolved_at IS NOT NULL)) AND ($severity='' OR severity=$severity) AND ($target='' OR target_id=$target) AND ($rule='' OR rule_id=$rule) AND ($search='' OR instr(lower(target_name||' '||title||' '||detail),lower($search))>0) AND ($allowed IS NULL OR target_id IN(SELECT value FROM json_each($allowed)))";
        (string, object?)[] args = [("$from", AlertJson.Time(from)), ("$to", AlertJson.Time(to)), ("$status", status ?? ""), ("$severity", severity ?? ""), ("$target", target ?? ""), ("$rule", rule ?? ""), ("$search", search ?? ""),("$allowed",allowedTargets is null?null:AlertJson.Write(allowedTargets))];
        var total = Read(db, null, "SELECT COUNT(*) count FROM incidents" + where, args).Single()["count"];
        var rows = Read(db, null, "SELECT * FROM incidents" + where + " ORDER BY triggered_at DESC,id DESC LIMIT 50 OFFSET $offset", [.. args, ("$offset", (page - 1) * 50)]);
        return new { total, page, pageSize = 50, items = rows };
    }
    public string? TargetOf(string id){using var db=Open();return Read(db,null,"SELECT target_id FROM incidents WHERE id=$id",("$id",id)).FirstOrDefault()?["target_id"] as string;}
    public object Detail(string id,bool includeContext=true,bool includeDeliveries=true)
    {
        using var db = Open(); var incident = Read(db, null, "SELECT * FROM incidents WHERE id=$id", ("$id", id)).FirstOrDefault() ?? throw new ArgumentException("告警不存在。");
        var evidence=includeContext?Read(db,null,"SELECT payload FROM incident_evidence WHERE incident_id=$id ORDER BY observed_at DESC,evidence_key DESC",("$id",id)).Select(r=>AlertJson.Read<AlertEvidence>((string)r["payload"]!)).ToList():[];
        return new { incident, evidence,evidenceLimit=30,
            evidenceNote=!includeContext?"当前账号未获授 SQL 与客户端诊断权限。":evidence.Count>0?"保留首条及最近 29 组上下文，随告警历史保存；SQL 字符串常量及注释隐藏，最多 1024 字符。":((string)incident["rule_id"]!).StartsWith("mysql_",StringComparison.Ordinal)?"MySQL 复制状态告警不直接对应业务 SQL；请核对通道线程、延迟与错误号。MySQL 日志关联诊断尚未接入。":(string)incident["rule_id"]! is "connection" or "query" or "stale" or "database" or "ag_replica" or "ag_database" or "disk_space" or "disk_critical"?"此类告警不直接对应单条业务 SQL；请查看状态说明和采集详情。":"当时未采集到会话上下文，或 SQL Server 中相应死锁事件已不可用。升级前的普通告警无法补造 SQL、客户端和用户信息。",
            deliveriesAllowed=includeDeliveries,events = Read(db, null, "SELECT * FROM events WHERE incident_id=$id ORDER BY time,id", ("$id", id)), deliveries = includeDeliveries?Read(db, null, "SELECT id,channel_id,recipient,status,attempts,created_at,updated_at,result_code,provider_id,next_attempt,json_extract(message,'$.channelName') channel_name FROM deliveries WHERE incident_id=$id ORDER BY created_at,id", ("$id", id)):[] };
    }
    public object Deliveries(int page)
    {
        if (page is < 1 or > 10000) throw new ArgumentException("页码无效。");
        using var db = Open(); return new { page, pageSize = 50, total = Read(db, null, "SELECT COUNT(*) count FROM deliveries").Single()["count"], items = Read(db, null, "SELECT id,incident_id,channel_id,recipient,status,attempts,created_at,updated_at,result_code,provider_id,next_attempt,json_extract(message,'$.channelName') channel_name FROM deliveries ORDER BY created_at DESC,id DESC LIMIT 50 OFFSET $offset", ("$offset", (page - 1) * 50)) };
    }
}
