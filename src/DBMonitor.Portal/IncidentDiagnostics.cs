using System.Text.Json;
using DBMonitor.Contracts;
using DBMonitor.Infrastructure;
using Microsoft.Data.Sqlite;

namespace DBMonitor.Portal;

public sealed record DiagnosisMetric(DateTimeOffset Time,double? WriteMs,double? ReadMs,double? PendingMs,double? Deadlocks,string? InstanceKey);
public sealed record DiagnosisLog(StoredDatabaseEvent Record,string Relation);
public sealed record DiagnosisView(string IncidentId,string TargetId,DateTimeOffset From,DateTimeOffset To,List<DiagnosisLog> Logs,
    object[] Coverage,List<DiagnosisMetric> Metrics,object[] Timeline,List<AlertEvidence> Evidence,bool Truncated,string Note,string[] NotConnected);

public sealed partial class AlertStore
{
    public Dictionary<string,object?> Incident(string id){using var db=Open();return Read(db,null,"SELECT * FROM incidents WHERE id=$id",("$id",id)).FirstOrDefault()??throw new ArgumentException("告警不存在。");}
    public List<AlertEvidence> Evidence(string id){using var db=Open();return Read(db,null,"SELECT payload FROM incident_evidence WHERE incident_id=$id ORDER BY observed_at",("$id",id)).Select(r=>AlertJson.Read<AlertEvidence>((string)r["payload"]!)).ToList();}
    public List<string> RecentIncidentIds(){using var db=Open();return Read(db,null,"SELECT id FROM incidents WHERE resolved_at IS NULL OR resolved_at>=$cut ORDER BY last_seen DESC",("$cut",AlertJson.Time(DateTimeOffset.UtcNow.AddDays(-2)))).Select(r=>(string)r["id"]!).ToList();}
    public string[] IncidentIdentities(string id){using var db=Open();return Read(db,null,"SELECT DISTINCT instance_key FROM incident_instances WHERE incident_id=$id",("$id",id)).Select(r=>(string)r["instance_key"]!).ToArray();}
    public void SupplementWindowEvents(string id,DatabaseEventStore logs)
    {
        using var db=Open();
        var spans=Read(db,null,"SELECT target_id,MIN(start_at) start_at,MAX(end_at) end_at FROM deadlock_windows WHERE incident_id=$id GROUP BY target_id",("$id",id));
        foreach(var span in spans)
        foreach(var item in logs.Events((string)span["target_id"]!,DateTimeOffset.Parse((string)span["start_at"]!),DateTimeOffset.Parse((string)span["end_at"]!),10001))
            if(item.Item.Event.Name=="xml_deadlock_report")SupplementDatabaseDeadlock((string)span["target_id"]!,item.Item.InstanceKey,item.Item.CollectorId,item.Endpoint,item.Item.Event);
    }
    public void RebuildDeadlockWindows(string id,IReadOnlyList<TargetSnapshot> samples)
    {
        var incident=Incident(id);var first=DateTimeOffset.Parse((string)incident["first_seen"]!);var last=DateTimeOffset.Parse((string)incident["last_seen"]!);
        using var db=Open();using var tx=db.BeginTransaction();TargetSnapshot? prior=null;
        foreach(var current in samples.OrderBy(t=>t.ObservedAt))
        {
            // Reconstruct from real positive counter deltas only. No guessed time margin.
            if(current.Id==(string)incident["target_id"]!&&current.ObservedAt>=first&&current.ObservedAt<=last)
            {
                if(DeadlockWindow.Identity(current) is {} identity)Run(db,tx,"INSERT OR IGNORE INTO incident_instances VALUES($id,$identity)",("$id",id),("$identity",identity));
                if((string)incident["rule_id"]! =="deadlock"&&DeadlockWindow.Create(current,prior) is {} window)
                {
                    var matches=Read(db,tx,"SELECT id FROM incidents WHERE target_id=$target AND rule_id='deadlock' AND first_seen<=$at AND last_seen>=$at",("$target",current.Id),("$at",AlertJson.Time(current.ObservedAt)));
                    if(matches.Count==1&&(string)matches[0]["id"]! ==id)SaveDeadlockWindow(db,tx,id,current.Id,window);
                }
            }
            prior=current;
        }
        foreach(var target in samples)foreach(var e in EvidenceFactory.Deadlocks(target))
            if(DeadlockWindow.Identity(target) is {} identity)SupplementDeadlock(db,tx,target.Id,identity,target.SourceCollectorId??"",target.Endpoint,e);
        tx.Commit();
    }
    public bool MatchesDeadlock(string id,StoredDatabaseEvent item,string endpoint)
    {
        if(item.Event.Name!="xml_deadlock_report")return false;
        using var db=Open();return Read(db,null,"SELECT incident_id FROM deadlock_windows WHERE instance_key=$i AND source=$c AND endpoint=$e AND start_at<$at AND end_at>=$at AND target_id=(SELECT target_id FROM incidents WHERE id=$id) GROUP BY incident_id",
            ("$i",item.InstanceKey),("$c",item.CollectorId),("$e",endpoint),("$at",AlertJson.Time(item.Event.EventTime)),("$id",id)) is var matches&&matches.Count==1&&(string)matches[0]["incident_id"]! ==id;
    }
    public void KeepDiagnosis(string id,List<DiagnosisLog> events,object[] coverage,List<DiagnosisMetric> metrics)
    {
        using var db=Open();using var tx=db.BeginTransaction();
        foreach(var item in events)
            Run(db,tx,"INSERT INTO incident_logs VALUES($id,$key,$payload) ON CONFLICT(incident_id,event_key) DO UPDATE SET payload=excluded.payload",
                ("$id",id),("$key",item.Record.InstanceKey+"/"+item.Record.Event.Key),("$payload",AlertJson.Write(item)));
        Run(db,tx,"DELETE FROM incident_logs WHERE incident_id=$id AND event_key NOT IN(SELECT event_key FROM incident_logs WHERE incident_id=$id ORDER BY json_extract(payload,'$.record.event.eventTime') LIMIT 500)",("$id",id));
        if(coverage.Length>0||metrics.Count>0)Run(db,tx,"INSERT INTO incident_diagnosis VALUES($id,$coverage,$metrics) ON CONFLICT(incident_id) DO UPDATE SET coverage=CASE WHEN excluded.coverage='[]' THEN incident_diagnosis.coverage ELSE excluded.coverage END,metrics=CASE WHEN excluded.metrics='[]' THEN incident_diagnosis.metrics ELSE excluded.metrics END",("$id",id),("$coverage",AlertJson.Write(coverage)),("$metrics",AlertJson.Write(metrics)));
        tx.Commit();
    }
    public (List<DiagnosisLog> Logs,object[] Coverage,List<DiagnosisMetric> Metrics) SavedDiagnosis(string id)
    {
        using var db=Open();var saved=Read(db,null,"SELECT * FROM incident_diagnosis WHERE incident_id=$id",("$id",id)).FirstOrDefault();
        return(Read(db,null,"SELECT payload FROM incident_logs WHERE incident_id=$id",("$id",id)).Select(r=>AlertJson.Read<DiagnosisLog>((string)r["payload"]!)).ToList(),
            saved is null?[]:AlertJson.Read<object[]>((string)saved["coverage"]!),saved is null?[]:AlertJson.Read<List<DiagnosisMetric>>((string)saved["metrics"]!));
    }
}

public sealed class IncidentDiagnostics(PortalSettings settings,AlertStore alerts,DatabaseEventStore logs)
{
    public List<TargetSnapshot> Samples(string target,DateTimeOffset from,DateTimeOffset to)
    {
        using var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=settings.DatabasePath,Mode=SqliteOpenMode.ReadOnly,DefaultTimeout=5}.ToString());db.Open();
        var sql=settings.Control is null?"SELECT payload FROM batches WHERE collector_id=$collector AND mode='live' AND collected_at>=$from AND collected_at<=$to ORDER BY collected_at LIMIT 2001":
            "SELECT payload FROM canonical_samples WHERE target_id=$target AND observed_at>=$from AND observed_at<=$to ORDER BY observed_at LIMIT 2001";
        return ControlStore.Rows(db,null,sql,("$collector",settings.CollectorId),("$target",target),("$from",AlertJson.Time(from)),("$to",AlertJson.Time(to)))
            .Select(r=>settings.Control is null?AlertJson.Read<SampleBatch>((string)r["payload"]!).Targets.FirstOrDefault(t=>t.Id==target):AlertJson.Read<TargetSnapshot>((string)r["payload"]!))
            .Where(t=>t is not null).Select(t=>t!).OrderBy(t=>t.ObservedAt).ToList();
    }
    public DiagnosisView Read(string id)
    {
        var incident=alerts.Incident(id);var target=(string)incident["target_id"]!;
        var first=DateTimeOffset.Parse((string)incident["first_seen"]!);var from=first.AddMinutes(-5);
        var requestedEnd=DateTimeOffset.Parse((string)incident["last_seen"]!).AddMinutes(5);
        var to=requestedEnd>from.AddHours(2)?from.AddHours(2):requestedEnd;
        var samples=Samples(target,from.AddMinutes(-3),to);
        alerts.RebuildDeadlockWindows(id,samples);
        alerts.SupplementWindowEvents(id,logs);
        var identities=alerts.IncidentIdentities(id);
        var received=logs.Events(target,from,to,1001);
        var selected=new List<DiagnosisLog>();
        foreach(var group in received.GroupBy(r=>r.Item.InstanceKey+"/"+r.Item.Event.Key))
        {
            var match=group.FirstOrDefault(r=>alerts.MatchesDeadlock(id,r.Item,r.Endpoint));
            var direct=match.Item is not null;var candidate=direct?match:group.First();
            if(direct)alerts.SupplementDatabaseDeadlock(target,candidate.Item.InstanceKey,candidate.Item.CollectorId,candidate.Endpoint,candidate.Item.Event);
            selected.Add(new(candidate.Item,direct?"direct":identities.Contains(candidate.Item.InstanceKey)?"clue":"unverified_instance"));
        }
        var coverage=logs.Coverage(target,from,to.AddMinutes(2));
        List<DiagnosisMetric> metrics=[];TargetSnapshot? prior=null;
        foreach(var s in samples)
        {
            if(s.ObservedAt>=from)metrics.Add(new(s.ObservedAt,AlertEngine.WriteLatency(s,prior).Value,AlertEngine.FileLatency(s,prior,"read").Value,
                AlertEngine.Rows(s,"io_pending")?.FirstOrDefault() is {} row?AlertEngine.Number(row,"oldest_pending_ms"):null,AlertEngine.Deadlocks(s,prior),DeadlockWindow.Identity(s)));
            prior=s;
        }
        var saved=alerts.SavedDiagnosis(id);
        var combined=selected.Concat(saved.Logs).DistinctBy(e=>e.Record.InstanceKey+"/"+e.Record.Event.Key).OrderBy(e=>e.Record.Event.EventTime).ToList();
        if(coverage.Length==0)coverage=saved.Coverage;if(metrics.Count==0)metrics=saved.Metrics;
        alerts.KeepDiagnosis(id,combined.Take(500).ToList(),coverage,metrics);
        using var db=alerts.Open();var transitions=AlertStore.Read(db,null,"SELECT time,kind,detail FROM events WHERE incident_id=$id ORDER BY time",("$id",id)).Cast<object>().ToArray();
        return new(id,target,from,to,combined.Take(500).ToList(),coverage,metrics,transitions,alerts.Evidence(id),received.Count>=1001||combined.Count>=500||samples.Count>=2001||to<requestedEnd,
            "默认关联首次异常前 5 分钟至最后异常后 5 分钟，最多 2 小时、500 条去重日志。直接证据仅指按计数区间匹配的死锁报告；同时间日志、活动 SQL 只能作为排查线索。SQL 字符串与注释已隐藏；日志仍可能包含业务信息，查看和导出均受诊断权限控制并审计。",
            ["Windows Event Log（尚未接入）","应用日志 / 客户端超时 -2（尚未接入）","专用扩展事件会话（本版不创建）"]);
    }
}

public sealed class IncidentDiagnosisWorker(IncidentDiagnostics diagnostics,AlertStore alerts,DatabaseEventStore logs,DiagnosticLog diagnosticLog):BackgroundService
{
    int position;
    protected override async Task ExecuteAsync(CancellationToken cancel)
    {
        while(!cancel.IsCancellationRequested)
        {
            try
            {
                var ids=alerts.RecentIncidentIds();var budget=System.Diagnostics.Stopwatch.StartNew();
                for(var n=0;n<Math.Min(20,ids.Count)&&budget.Elapsed<TimeSpan.FromSeconds(20);n++)
                {
                    if(cancel.IsCancellationRequested)break;
                    var id=ids[position++%ids.Count];
                    try{diagnostics.Read(id);}catch(Exception e) when(!cancel.IsCancellationRequested){diagnosticLog.Emit("incident_diagnosis_failed","warning",fields:[("errorType",e.GetType().Name)]);}
                    await Task.Delay(25,cancel);
                }
                position=ids.Count==0?0:position%ids.Count;
                logs.Cleanup(DateTimeOffset.UtcNow);
            }
            catch(OperationCanceledException) when(cancel.IsCancellationRequested){break;}
            catch(Exception e){diagnosticLog.Emit("incident_diagnosis_failed","warning",fields:[("errorType",e.GetType().Name)]);}
            try{await Task.Delay(TimeSpan.FromSeconds(60),cancel);}catch(OperationCanceledException){break;}
        }
    }
}
