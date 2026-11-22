using System.Globalization;
using DBMonitor.Contracts;
using Microsoft.Data.Sqlite;

namespace DBMonitor.Portal;

public sealed record AlertEvidence(string Key,string Kind,DateTimeOffset ObservedAt,string Summary,List<Dictionary<string,object?>> Sessions);
public static class EvidenceFactory
{
    static readonly string[] Fields=["session_id","request_id","login_time","database_id","database_name","database_user_id","login_name","original_login_name","host_name","program_name","host_process_id","client_net_address","status","blocking_session_id","wait_type","wait_time","total_elapsed_time","command","cpu_time","logical_reads","reads","writes","is_blocker","sql_source","sql_text","sql_policy","process_id","is_victim","wait_resource","lock_mode","isolation_level","total_processes"];
    static Dictionary<string,object?> Clean(Dictionary<string,object?> row)
    {
        var result=new Dictionary<string,object?>();
        foreach(var name in Fields)
        {
            var text=AlertEngine.Text(row,name);if(text is null)continue;
            result[name]=name=="sql_text"?SqlTextPrivacy.Sanitize(text):text.Truncate(512);
        }
        return result;
    }
    public static List<AlertEvidence> Deadlocks(TargetSnapshot target)
    {
        var rows=AlertEngine.Rows(target,"deadlock_reports")??[];
        List<AlertEvidence> result=[];
        foreach(var group in rows.Where(r=>AlertEngine.Text(r,"event_id") is not null).GroupBy(r=>AlertEngine.Text(r,"event_id")).Take(10))
        {
            var first=group.First();var id=group.Key!;
            if(id.Length!=64||!id.All(Uri.IsHexDigit)||!DateTimeOffset.TryParse(AlertEngine.Text(first,"event_time"),CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal,out var time))continue;
            if(time>target.ObservedAt.AddSeconds(30))continue;
            result.Add(new("deadlock/"+id,"deadlock",time,"SQL Server system_health 死锁事件；仅显示仍可取得的事件样例，参与者可能因数量上限不完整。",group.Take(20).Select(Clean).ToList()));
        }
        return result;
    }
    public static List<AlertEvidence> For(string rule,TargetSnapshot? target,TargetSnapshot? previous)
    {
        if(target?.Connected!=true)return [];
        if(rule=="deadlock")return previous is null?[]:Deadlocks(target).Where(e=>e.ObservedAt>previous.ObservedAt&&e.ObservedAt<=target.ObservedAt).ToList();
        if(rule is not ("blocking" or "read_latency" or "write_latency" or "long_io" or "file_read_spike" or "file_write_spike" or "io_wait" or "request_duration"))return [];
        var rows=AlertEngine.Rows(target,"session_context");if(rows is null)return [];
        var selected=rows.Where(r=>rule=="blocking"?(AlertEngine.Number(r,"blocking_session_id")>0||AlertEngine.True(r,"is_blocker")):AlertEngine.Text(r,"sql_source")=="current_statement").Take(20).ToList();
        if(rule is "io_wait" or "request_duration")
        {
            var candidates=(rule=="request_duration"?AlertEngine.ApplicationRequests(target):AlertEngine.Rows(target,"io_waits"))??[];
            var sessionIds=(rule=="request_duration"?candidates.OrderByDescending(r=>AlertEngine.Number(r,"total_elapsed_time")).Take(1):candidates)
                .Select(r=>AlertEngine.Text(r,"session_id")).ToHashSet();
            selected=selected.Where(r=>sessionIds.Contains(AlertEngine.Text(r,"session_id"))).ToList();
        }
        if(selected.Count==0)return [];
        var time=DateTimeOffset.TryParse(AlertEngine.Text(selected[0],"captured_at"),out var captured)?captured:target.ObservedAt;
        if(time<target.ObservedAt.AddSeconds(-30)||time>target.ObservedAt.AddSeconds(30))time=target.ObservedAt;
        return [new("sessions/"+AlertJson.Time(time),rule=="blocking"?"blocking":"concurrent",time,
            rule=="blocking"?"采样时的阻塞关系；休眠阻塞者显示最近一批 SQL，不保证该批 SQL 就是持锁语句。":"同期活动 SQL，仅用于关联排查，不能据此判定 I/O 异常根因。",selected.Select(Clean).ToList())];
    }
}

public sealed partial class AlertStore
{
    static void SaveEvidence(SqliteConnection db,SqliteTransaction tx,string incident,AlertEvidence evidence)
    {
        if(evidence.Kind=="deadlock")
        {
            var participants=string.Join("/",evidence.Sessions.Select(s=>AlertEngine.Text(s,"process_id")??AlertEngine.Text(s,"session_id")).Order(StringComparer.Ordinal));
            foreach(var saved in Read(db,tx,"SELECT payload FROM incident_evidence WHERE incident_id=$id AND kind='deadlock' AND observed_at=$at",("$id",incident),("$at",AlertJson.Time(evidence.ObservedAt))))
            {
                var other=AlertJson.Read<AlertEvidence>((string)saved["payload"]!);
                var old=string.Join("/",other.Sessions.Select(s=>AlertEngine.Text(s,"process_id")??AlertEngine.Text(s,"session_id")).Order(StringComparer.Ordinal));
                if(participants==old){evidence=evidence with{Key=other.Key};break;}
            }
        }
        Run(db,tx,"INSERT INTO incident_evidence VALUES($incident,$key,$time,$kind,$json) ON CONFLICT(incident_id,evidence_key) DO UPDATE SET payload=excluded.payload",("$incident",incident),("$key",evidence.Key),("$time",AlertJson.Time(evidence.ObservedAt)),("$kind",evidence.Kind),("$json",AlertJson.Write(evidence)));
        // Preserve the first snapshot and the most recent 29, including after recovery.
        Run(db,tx,"DELETE FROM incident_evidence WHERE incident_id=$id AND evidence_key NOT IN(SELECT evidence_key FROM incident_evidence WHERE incident_id=$id ORDER BY observed_at DESC,evidence_key DESC LIMIT 29) AND evidence_key<>(SELECT evidence_key FROM incident_evidence WHERE incident_id=$id ORDER BY observed_at,evidence_key LIMIT 1)",("$id",incident));
    }
    void SupplementDeadlocks(SqliteConnection db,SqliteTransaction tx,SampleBatch batch)
    {
        foreach(var target in batch.Targets.Where(t=>t.Connected&&portalSettings.ActiveTargets.Any(e=>e.Id==t.Id&&e.Kind=="instance")))
        foreach(var evidence in EvidenceFactory.Deadlocks(target))
        {
            var identity=DeadlockWindow.Identity(target);
            if(identity is not null)SupplementDeadlock(db,tx,target.Id,identity,target.SourceCollectorId??"",target.Endpoint,evidence);

        }
    }
}
