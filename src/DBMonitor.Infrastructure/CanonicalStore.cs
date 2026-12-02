using System.Text.Json;
using DBMonitor.Contracts;
using Microsoft.Data.Sqlite;
using static DBMonitor.Infrastructure.ControlStore;

namespace DBMonitor.Infrastructure;

public sealed record CanonicalSample(long Sequence,TargetSnapshot Target,string BatchId,string ReceivedAt);
public sealed class CanonicalStore(string databasePath,ControlStore control,DiagnosticLog log)
{
    static string Time(DateTimeOffset value)=>value.ToUniversalTime().ToString("O");
    SqliteConnection Open(){var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=databasePath,DefaultTimeout=10}.ToString());db.Open();return db;}
    public void Initialize(string? legacyCollector)
    {
        using var db=Open();Run(db,null,"""
            CREATE TABLE IF NOT EXISTS canonical_samples(seq INTEGER PRIMARY KEY AUTOINCREMENT,target_id TEXT NOT NULL,observed_at TEXT NOT NULL,received_at TEXT NOT NULL,collector_id TEXT NOT NULL,batch_id TEXT NOT NULL,payload TEXT NOT NULL,UNIQUE(collector_id,batch_id,target_id));
            CREATE INDEX IF NOT EXISTS canonical_target_time ON canonical_samples(target_id,observed_at);
            CREATE INDEX IF NOT EXISTS canonical_time ON canonical_samples(observed_at);
            CREATE TABLE IF NOT EXISTS candidate_targets(collector_id TEXT NOT NULL,target_id TEXT NOT NULL,observed_at TEXT NOT NULL,received_at TEXT NOT NULL,batch_id TEXT NOT NULL,payload TEXT NOT NULL,PRIMARY KEY(collector_id,target_id));
            CREATE TABLE IF NOT EXISTS selected_sources(target_id TEXT PRIMARY KEY,collector_id TEXT NOT NULL,observed_at TEXT NOT NULL,received_at TEXT NOT NULL,batch_id TEXT NOT NULL,payload TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS fleet_meta(key TEXT PRIMARY KEY,value TEXT NOT NULL);
            """);
        if(string.IsNullOrWhiteSpace(legacyCollector))return;
        var marker="legacy_imported:"+legacyCollector;
        if(Rows(db,null,"SELECT value FROM fleet_meta WHERE key=$key",("$key",marker)).Count>0)return;
        // Preserve the original cutover when correcting a legacy collector mapping.
        // Later raw backup batches must not be reintroduced as canonical history.
        var cutover=Rows(db,null,"SELECT value FROM fleet_meta WHERE key='legacy_imported'").FirstOrDefault()?["value"] as string??Time(DateTimeOffset.UtcNow);
        var targets=control.Read().Targets.Select(t=>t.Id).ToHashSet();var count=0;
        using var tx=db.BeginTransaction();
        using(var cmd=Command(db,tx,"SELECT payload,received_at FROM batches WHERE collector_id=$id AND mode='live' AND collected_at>=$cut AND collected_at<=$before ORDER BY collected_at,batch_id",("$id",legacyCollector),("$cut",Time(DateTimeOffset.UtcNow.AddDays(-7))),("$before",cutover)))
        using(var reader=cmd.ExecuteReader())while(reader.Read())
        {
            var batch=JsonSerializer.Deserialize<SampleBatch>(reader.GetString(0),Wire.Json)!;count++;
            foreach(var t in batch.Targets.Where(t=>targets.Contains(t.Id)))SaveSelected(db,tx,t with{SourceCollectorId=batch.CollectorId},batch.BatchId.ToString(),reader.GetString(1));
        }
        Run(db,tx,"INSERT OR IGNORE INTO fleet_meta VALUES('legacy_imported',$time)",("$time",cutover));
        Run(db,tx,"INSERT INTO fleet_meta VALUES($key,$time)",("$key",marker),("$time",cutover));tx.Commit();log.Emit("history_imported",fields:[("count",count),("sourceCollector",legacyCollector)]);
    }
    static void SaveSelected(SqliteConnection db,SqliteTransaction tx,TargetSnapshot t,string batch,string received)
    {
        var payload=JsonSerializer.Serialize(t,Wire.Json);var time=Time(t.ObservedAt);
        Run(db,tx,"INSERT OR IGNORE INTO canonical_samples(target_id,observed_at,received_at,collector_id,batch_id,payload) VALUES($target,$time,$received,$collector,$batch,$payload)",("$target",t.Id),("$time",time),("$received",received),("$collector",t.SourceCollectorId??""),("$batch",batch),("$payload",payload));
        Run(db,tx,"INSERT INTO selected_sources VALUES($target,$collector,$time,$received,$batch,$payload) ON CONFLICT(target_id) DO UPDATE SET collector_id=excluded.collector_id,observed_at=excluded.observed_at,received_at=excluded.received_at,batch_id=excluded.batch_id,payload=excluded.payload WHERE excluded.observed_at>selected_sources.observed_at",("$target",t.Id),("$time",time),("$received",received),("$collector",t.SourceCollectorId??""),("$batch",batch),("$payload",payload));
    }
    public void Accept(SqliteConnection db,SqliteTransaction tx,SampleBatch batch,DateTimeOffset received)
    {
        var doc=control.Read();
        foreach(var input in batch.Targets)
        {
            var def=doc.Targets.SingleOrDefault(t=>t.Enabled&&t.Id==input.Id&&t.Collectors.Contains(batch.CollectorId));if(def is null)continue;
            var payload=JsonSerializer.Serialize(input with{SourceCollectorId=batch.CollectorId},Wire.Json);
            Run(db,tx,"INSERT INTO candidate_targets VALUES($collector,$target,$time,$received,$batch,$payload) ON CONFLICT(collector_id,target_id) DO UPDATE SET observed_at=excluded.observed_at,received_at=excluded.received_at,batch_id=excluded.batch_id,payload=excluded.payload WHERE excluded.observed_at>candidate_targets.observed_at",("$collector",batch.CollectorId),("$target",input.Id),("$time",Time(input.ObservedAt)),("$received",Time(received)),("$batch",batch.BatchId.ToString()),("$payload",payload));
            var candidates=Rows(db,tx,"SELECT collector_id,batch_id,received_at,payload FROM candidate_targets WHERE target_id=$id",("$id",input.Id)).Select(r=>new{Collector=(string)r["collector_id"]!,Batch=(string)r["batch_id"]!,Received=(string)r["received_at"]!,Target=JsonSerializer.Deserialize<TargetSnapshot>((string)r["payload"]!,Wire.Json)!})
                .Where(r=>def.Collectors.Contains(r.Collector)&&doc.Collectors.Any(c=>c.Id==r.Collector&&c.Enabled)&&r.Target.ObservedAt>=received.AddSeconds(-120)&&r.Target.ObservedAt<=received.AddSeconds(30)&&string.Equals(r.Target.Endpoint,$"{def.Host}:{def.Port}",StringComparison.OrdinalIgnoreCase)&&r.Target.Kind==def.Kind&&r.Target.DatabaseType==def.DatabaseType).ToList();
            var previous=Rows(db,tx,"SELECT collector_id,observed_at FROM selected_sources WHERE target_id=$id",("$id",input.Id)).FirstOrDefault();var current=previous?["collector_id"] as string;
            var chosen=candidates.OrderByDescending(c=>c.Target.Connected).ThenBy(c=>c.Collector==def.PreferredCollector?0:c.Collector==current?1:2).ThenByDescending(c=>c.Target.ObservedAt).FirstOrDefault();
            if(chosen is null)continue;
            if(previous is not null&&chosen.Target.ObservedAt<=DateTimeOffset.Parse((string)previous["observed_at"]!))continue;
            SaveSelected(db,tx,chosen.Target,chosen.Batch,chosen.Received);
            if(current is not null&&current!=chosen.Collector)log.Emit("source_changed","warning",input.Id,chosen.Batch,("previousCollector",current),("sourceCollector",chosen.Collector),("reason","preferred_unavailable_or_recovered"));
        }
        Run(db,tx,"DELETE FROM canonical_samples WHERE observed_at<$cut;DELETE FROM candidate_targets WHERE observed_at<$cut",("$cut",Time(received.AddDays(-7))));
    }
}
