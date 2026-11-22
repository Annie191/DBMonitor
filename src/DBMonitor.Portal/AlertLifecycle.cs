using DBMonitor.Contracts;
namespace DBMonitor.Portal;

public sealed partial class AlertStore
{
    public void Apply(IReadOnlyList<AlertSignal> signals, DateTimeOffset observed, bool notify, string? cursor = null, string? previousBatch = null,SampleBatch? contextBatch=null,Dictionary<string,string>? metadata=null)
    {
        var rules = Rules().ToDictionary(r => r.Id); var channels = Channels();
        using var db = Open(); using var tx = db.BeginTransaction();
        foreach (var signal in signals)
        {
            var sampleTime=signal.ObservedAt??observed;
            if(sampleTime>observed.AddSeconds(30))sampleTime=observed;
            var stamp=AlertJson.Time(sampleTime);
            var rule = rules[signal.RuleId]; if (!rule.Enabled) continue;
            var key = signal.TargetId + "/" + signal.RuleId+(signal.Scope is null?"":"/"+Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(signal.Scope))));
            var saved = Read(db, tx, "SELECT config FROM conditions WHERE key=$key", ("$key", key)).FirstOrDefault();
            var condition = saved is null ? new AlertCondition(key, rule.Id, signal.TargetId, signal.TargetName, 0, 0, null, null, "") : AlertJson.Read<AlertCondition>((string)saved["config"]!);
            if (string.CompareOrdinal(condition.LastSample, stamp) >= 0) continue;
            if (condition.LastSample.Length > 0 && sampleTime - DateTimeOffset.Parse(condition.LastSample) > TimeSpan.FromSeconds(180))
                { condition = condition with { BadCount = 0, GoodCount = 0, FirstBad = condition.IncidentId is null ? null : condition.FirstBad }; Run(db,tx,"DELETE FROM pending_deadlock_windows WHERE condition_key=$key",("$key",key)); }
            condition = condition with { LastSample = stamp };
            if(signal.DeadlockWindow is {} pendingWindow)Run(db,tx,"INSERT OR IGNORE INTO pending_deadlock_windows VALUES($key,$start,$payload)",("$key",key),("$start",AlertJson.Time(pendingWindow.Start)),("$payload",AlertJson.Write(pendingWindow)));
            else if(signal.RuleId=="deadlock"&&signal.Bad!=true)Run(db,tx,"DELETE FROM pending_deadlock_windows WHERE condition_key=$key",("$key",key));
            if (signal.Bad is null) condition = condition with { BadCount = 0, GoodCount = 0, FirstBad = condition.IncidentId is null ? null : condition.FirstBad };
            else if (signal.Bad.Value)
            {
                condition = condition with { BadCount = Math.Min(condition.BadCount + 1, 100), GoodCount = 0, FirstBad = condition.FirstBad ?? stamp };
                if (condition.IncidentId is null && condition.BadCount >= rule.TriggerSamples)
                {
                    var id = Guid.NewGuid().ToString(); condition = condition with { IncidentId = id };
                    Run(db, tx, "INSERT INTO incidents VALUES($id,$key,$target,$name,$rule,$title,$severity,$first,$time,$time,NULL,NULL,NULL,$detail,$value,$backfilled)",
                        ("$id", id), ("$key", key), ("$target", signal.TargetId), ("$name", signal.TargetName), ("$rule", rule.Id), ("$title", rule.Name), ("$severity", rule.Severity), ("$first", condition.FirstBad), ("$time", stamp), ("$detail", signal.Detail), ("$value", signal.Value), ("$backfilled", notify ? 0 : 1));
                    Transition(id, "firing");
                }
                else if (condition.IncidentId is not null) Run(db, tx, "UPDATE incidents SET last_seen=$time,detail=$detail,value=$value WHERE id=$id", ("$time", stamp), ("$detail", signal.Detail), ("$value", signal.Value), ("$id", condition.IncidentId));
            }
            else
            {
                condition = condition with { BadCount = 0, GoodCount = Math.Min(condition.GoodCount + 1, 100) };
                if (condition.IncidentId is not null && condition.GoodCount >= rule.RecoverySamples)
                {
                    Run(db, tx, "UPDATE incidents SET resolved_at=$time,last_seen=$time WHERE id=$id", ("$time", stamp), ("$id", condition.IncidentId));
                    Transition(condition.IncidentId, "resolved");
                    condition = condition with { IncidentId = null, FirstBad = null, GoodCount = 0 };
                }
                else if (condition.IncidentId is null) condition = condition with { FirstBad = null };
            }
            if(signal.Bad==true&&condition.IncidentId is string evidenceIncident)
                {
                if(contextBatch?.Targets.FirstOrDefault(t=>t.Id==signal.TargetId) is {} contextTarget&&DeadlockWindow.Identity(contextTarget) is {} identity)Run(db,tx,"INSERT OR IGNORE INTO incident_instances VALUES($id,$identity)",("$id",evidenceIncident),("$identity",identity));
                if(signal.RuleId=="deadlock"){
                    foreach(var pending in Read(db,tx,"SELECT payload FROM pending_deadlock_windows WHERE condition_key=$key",("$key",key)))SaveDeadlockWindow(db,tx,evidenceIncident,signal.TargetId,AlertJson.Read<DeadlockWindow>((string)pending["payload"]!));
                    Run(db,tx,"DELETE FROM pending_deadlock_windows WHERE condition_key=$key",("$key",key));
                }
                foreach(var evidence in signal.Evidence??[])SaveEvidence(db,tx,evidenceIncident,evidence);
                }
            Run(db, tx, "INSERT INTO conditions VALUES($key,$json) ON CONFLICT(key) DO UPDATE SET config=excluded.config", ("$key", key), ("$json", AlertJson.Write(condition)));
            void Transition(string incidentId, string transition)
            {
                var eventId = Guid.NewGuid().ToString();
                Run(db, tx, "INSERT INTO events VALUES($id,$incident,$time,$kind,$detail,'engine')", ("$id", eventId), ("$incident", incidentId), ("$time", stamp), ("$kind", transition), ("$detail", signal.Detail));
                if (!notify) return; // Backfill updates history but can never enqueue external messages.
                foreach (var channel in channels.Where(c=>c.Matches(signal.TargetId,portalSettings.ActiveTargets.FirstOrDefault(t=>t.Id==signal.TargetId)?.Environment)))
                {
                    string? skip = !rule.Notify ? "rule_notifications_off" : !channel.Enabled ? "channel_disabled" : channel.MinimumSeverity == "critical" && rule.Severity != "critical" ? "below_severity" : transition == "resolved" && !channel.Recovery ? "recovery_disabled" : null;
                    foreach (var recipient in channel.Recipients.Count > 0 ? channel.Recipients : [""])
                    {
                        var deliveryId = Guid.NewGuid().ToString();
                        var message = new AlertMessage(deliveryId, incidentId, transition, rule.Severity, signal.TargetName, rule.Name, signal.Detail, sampleTime, channel.Version, signal.TargetId, channel.Name);
                        Enqueue(db, tx, eventId, channel.Id, recipient, message, skip ?? (recipient == "" ? "no_recipients" : null));
                    }
                }
            }
        }
        if(contextBatch is not null)SupplementDeadlocks(db,tx,contextBatch);
        if (cursor is not null) SetMeta(db, tx, "cursor", cursor);
        if (previousBatch is not null) SetMeta(db, tx, "previous_batch", previousBatch);
        if(metadata is not null)foreach(var pair in metadata)SetMeta(db,tx,pair.Key,pair.Value);
        SetMeta(db, tx, "engine_tick", AlertJson.Time(DateTimeOffset.UtcNow));
        tx.Commit();
    }
    static void Enqueue(Microsoft.Data.Sqlite.SqliteConnection db, Microsoft.Data.Sqlite.SqliteTransaction tx, string eventId, string channel, string recipient, AlertMessage message, string? skipped)
    {
        var now = AlertJson.Time(DateTimeOffset.UtcNow);
        Run(db, tx, "INSERT OR IGNORE INTO deliveries(id,event_id,incident_id,channel_id,recipient,message,status,created_at,updated_at,next_attempt,result_code) VALUES($id,$event,$incident,$channel,$recipient,$message,$status,$now,$now,$now,$code)",
            ("$id", message.DeliveryId), ("$event", eventId), ("$incident", message.IncidentId), ("$channel", channel), ("$recipient", recipient), ("$message", AlertJson.Write(message)), ("$status", skipped is null ? "queued" : "skipped"), ("$now", now), ("$code", skipped));
    }
    public int QueueTest(string channelId, string actor)
    {
        var channel = Channels().SingleOrDefault(c => c.Id == channelId) ?? throw new ArgumentException("未知通道。"); channel.Validate(true);
        using var db = Open(); using var tx = db.BeginTransaction();
        var now = DateTimeOffset.UtcNow; var eventId = Guid.NewGuid().ToString();
        foreach (var recipient in channel.Recipients) Enqueue(db, tx, eventId, channel.Id, recipient, new(Guid.NewGuid().ToString(), "", "test", "critical", "DB Monitor Portal", "通道测试", "这是一条由管理员手动发起的通知测试。", now, channel.Version, "", channel.Name), null);
        Audit(db, tx, actor, "test_queued", channel.Id); tx.Commit(); return channel.Recipients.Count;
    }
    public void Acknowledge(string id, string actor)
    {
        using var db = Open(); using var tx = db.BeginTransaction(); var now = AlertJson.Time(DateTimeOffset.UtcNow);
        if (Read(db, tx, "SELECT id FROM incidents WHERE id=$id", ("$id", id)).Count == 0) throw new ArgumentException("告警不存在。");
        if (Run(db, tx, "UPDATE incidents SET ack_at=$time,ack_by=$actor WHERE id=$id AND ack_at IS NULL", ("$time", now), ("$actor", actor), ("$id", id)) == 1)
            Run(db, tx, "INSERT INTO events VALUES($event,$id,$time,'acknowledged','已确认；故障状态继续由实际采样决定。',$actor)", ("$event", Guid.NewGuid().ToString()), ("$id", id), ("$time", now), ("$actor", actor));
        tx.Commit();
    }
    public void RecoverInterruptedDeliveries()
    {
        using var db = Open(); Run(db, null, "UPDATE deliveries SET status='unknown',result_code='process_interrupted',updated_at=$now WHERE status='sending'", ("$now", AlertJson.Time(DateTimeOffset.UtcNow)));
    }
    public DeliveryWork? ClaimDelivery()
    {
        using var db = Open(); using var tx = db.BeginTransaction(); var now = AlertJson.Time(DateTimeOffset.UtcNow);
        var row = Read(db, tx, "SELECT * FROM deliveries WHERE status='queued' AND next_attempt<=$now ORDER BY created_at,id LIMIT 1", ("$now", now)).FirstOrDefault();
        if (row is null) return null;
        Run(db, tx, "UPDATE deliveries SET status='sending',attempts=attempts+1,updated_at=$now WHERE id=$id", ("$now", now), ("$id", row["id"])); tx.Commit();
        return new((string)row["id"]!, (string)row["channel_id"]!, (string)row["recipient"]!, AlertJson.Read<AlertMessage>((string)row["message"]!), Convert.ToInt32(row["attempts"]) + 1);
    }
    public void CompleteDelivery(DeliveryWork work, DeliveryResult result)
    {
        using var db = Open(); var now = DateTimeOffset.UtcNow;
        var retry = result.Status == "retry" && work.Attempt < 3;
        Run(db, null, "UPDATE deliveries SET status=$status,result_code=$code,provider_id=$provider,updated_at=$now,next_attempt=$next WHERE id=$id AND status='sending'", ("$id", work.Id), ("$status", retry ? "queued" : result.Status == "retry" ? "failed" : result.Status), ("$code", result.Code), ("$provider", result.ProviderId), ("$now", AlertJson.Time(now)), ("$next", AlertJson.Time(now.AddSeconds(Math.Max(work.Attempt * 60 + Random.Shared.Next(1, 11), result.RetryAfterSeconds ?? 0)))));
    }
    public void Cleanup(DateTimeOffset now)
    {
        using var db = Open(); using var tx = db.BeginTransaction(); var cutoff = AlertJson.Time(now.AddDays(-RetentionDays));
        Run(db, tx, "DELETE FROM incident_instances WHERE incident_id IN (SELECT id FROM incidents WHERE resolved_at<$cutoff); DELETE FROM incident_logs WHERE incident_id IN (SELECT id FROM incidents WHERE resolved_at<$cutoff); DELETE FROM incident_diagnosis WHERE incident_id IN (SELECT id FROM incidents WHERE resolved_at<$cutoff); DELETE FROM deadlock_windows WHERE incident_id IN (SELECT id FROM incidents WHERE resolved_at<$cutoff); DELETE FROM incident_evidence WHERE incident_id IN (SELECT id FROM incidents WHERE resolved_at<$cutoff); DELETE FROM events WHERE incident_id IN (SELECT id FROM incidents WHERE resolved_at<$cutoff); DELETE FROM deliveries WHERE incident_id IN (SELECT id FROM incidents WHERE resolved_at<$cutoff) OR (incident_id='' AND created_at<$cutoff); DELETE FROM incidents WHERE resolved_at<$cutoff; DELETE FROM audit WHERE time<$cutoff;", ("$cutoff", cutoff)); tx.Commit();
    }
}
