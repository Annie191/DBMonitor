using DBMonitor.Contracts;
using Microsoft.Data.Sqlite;

namespace DBMonitor.Portal;

public sealed record DeadlockWindow(string InstanceKey,string Source,string Endpoint,DateTimeOffset Start,DateTimeOffset End)
{
    public static string? Identity(TargetSnapshot target)
    {
        var identity=AlertEngine.Rows(target,"identity")?.FirstOrDefault();
        var boot=AlertEngine.Rows(target,"instances")?.FirstOrDefault();
        return identity is null||boot is null?null:DatabaseEventPolicy.InstanceKey(AlertEngine.Text(identity,"server_name"),AlertEngine.Text(identity,"physical_host"),AlertEngine.Text(boot,"sqlserver_start_time"));
    }
    public static DeadlockWindow? Create(TargetSnapshot? current,TargetSnapshot? prior)
    {
        if(!AlertEngine.ValidInterval(current,prior)||AlertEngine.Deadlocks(current,prior) is not >0||Identity(current!) is not {} identity||identity!=Identity(prior!))return null;
        return new(identity,current!.SourceCollectorId??"",current.Endpoint,prior!.ObservedAt,current.ObservedAt);
    }
}

public sealed partial class AlertStore
{
    static void SaveDeadlockWindow(SqliteConnection db,SqliteTransaction tx,string id,string target,DeadlockWindow w)=>
        Run(db,tx,"INSERT OR IGNORE INTO deadlock_windows VALUES($id,$target,$identity,$source,$endpoint,$start,$end)",
            ("$id",id),("$target",target),("$identity",w.InstanceKey),("$source",w.Source),("$endpoint",w.Endpoint),("$start",AlertJson.Time(w.Start)),("$end",AlertJson.Time(w.End)));
    static void SupplementDeadlock(SqliteConnection db,SqliteTransaction tx,string target,string identity,string source,string endpoint,AlertEvidence evidence)
    {
        var matches=Read(db,tx,"SELECT DISTINCT incident_id FROM deadlock_windows WHERE target_id=$target AND instance_key=$identity AND source=$source AND endpoint=$endpoint AND start_at<$time AND end_at>=$time",
            ("$target",target),("$identity",identity),("$source",source),("$endpoint",endpoint),("$time",AlertJson.Time(evidence.ObservedAt)));
        // An ambiguous match is a clue only, never direct evidence in two incidents.
        if(matches.Count==1)SaveEvidence(db,tx,(string)matches[0]["incident_id"]!,evidence);
    }
    public void SupplementDatabaseDeadlock(string target,string identity,string source,string endpoint,DatabaseEvent e)
    {
        if(e.Name!="xml_deadlock_report"||e.Sessions is not {Count:>0})return;
        e=DatabaseEventPolicy.Clean(e);
        using var db=Open();using var tx=db.BeginTransaction();
        SupplementDeadlock(db,tx,target,identity,source,endpoint,new("xel/"+e.Key,"deadlock",e.EventTime,
            "system_health XEL 死锁报告；按同一实例启动代次和计数采样区间补充，恢复后仍可补入。"+(e.Truncated?" 参与者或文本已截断。":""),
            e.Sessions!.Select(s=>s.ToDictionary(p=>p.Key,p=>(object?)p.Value)).ToList()));
        tx.Commit();
    }
}
