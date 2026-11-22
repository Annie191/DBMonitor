using System.Text.Json;
using DBMonitor.Contracts;
using Microsoft.Data.Sqlite;

namespace DBMonitor.Infrastructure;

public sealed class DatabaseEventStore
{
    readonly string connection;
    public DatabaseEventStore(string path)
    {
        connection=new SqliteConnectionStringBuilder{DataSource=path,DefaultTimeout=10}.ToString();
        using var db=Open();ControlStore.Run(db,null,"""
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS database_event_receipts(collector TEXT,batch TEXT,received_at TEXT,PRIMARY KEY(collector,batch));
            CREATE TABLE IF NOT EXISTS database_events(instance_key TEXT,event_key TEXT,event_time TEXT,payload TEXT,PRIMARY KEY(instance_key,event_key));
            CREATE INDEX IF NOT EXISTS database_event_time ON database_events(event_time);
            CREATE TABLE IF NOT EXISTS database_event_targets(target TEXT,instance_key TEXT,event_key TEXT,collector TEXT,endpoint TEXT,collected_at TEXT,received_at TEXT,PRIMARY KEY(target,instance_key,event_key,collector));
            CREATE INDEX IF NOT EXISTS database_event_target ON database_event_targets(target,received_at);
            CREATE TABLE IF NOT EXISTS database_source_coverage(target TEXT,collector TEXT,instance_key TEXT,source TEXT,collected_at TEXT,payload TEXT,PRIMARY KEY(target,collector,instance_key,source,collected_at));
            CREATE INDEX IF NOT EXISTS database_coverage_time ON database_source_coverage(target,collected_at);
            """);
    }
    public SqliteConnection Open(){var db=new SqliteConnection(connection);db.Open();return db;}
    static string Time(DateTimeOffset t)=>t.ToUniversalTime().ToString("O");
    public bool Accept(DatabaseEventBatch b,DateTimeOffset received)
    {
        if(!DatabaseEventPolicy.Valid(b,received))throw new ArgumentException("Invalid database event batch.");
        using var db=Open();using var tx=db.BeginTransaction();
        var inserted=ControlStore.Run(db,tx,"INSERT OR IGNORE INTO database_event_receipts VALUES($c,$b,$r)",("$c",b.CollectorId),("$b",b.BatchId.ToString()),("$r",Time(received)));
        if(inserted>0)
        {
            foreach(var item in b.Events)
            {
                var e=DatabaseEventPolicy.Clean(item);
                ControlStore.Run(db,tx,"INSERT OR IGNORE INTO database_events VALUES($i,$k,$t,$p)",("$i",b.InstanceKey),("$k",e.Key),("$t",Time(e.EventTime)),("$p",JsonSerializer.Serialize(e,Wire.Json)));
                ControlStore.Run(db,tx,"INSERT OR IGNORE INTO database_event_targets VALUES($t,$i,$k,$c,$e,$at,$r)",("$t",b.TargetId),("$i",b.InstanceKey),("$k",e.Key),("$c",b.CollectorId),("$e",b.Endpoint),("$at",Time(b.CollectedAt)),("$r",Time(received)));
            }
            foreach(var c in b.Coverage)ControlStore.Run(db,tx,"INSERT OR IGNORE INTO database_source_coverage VALUES($t,$c,$i,$s,$at,$p)",("$t",b.TargetId),("$c",b.CollectorId),("$i",b.InstanceKey),("$s",c.Source),("$at",Time(b.CollectedAt)),("$p",JsonSerializer.Serialize(c,Wire.Json)));
        }
        tx.Commit();return inserted==0;
    }
    public List<(StoredDatabaseEvent Item,string Endpoint)> Events(string target,DateTimeOffset from,DateTimeOffset to,int limit=501)
    {
        using var db=Open();
        return ControlStore.Rows(db,null,"""
            SELECT e.payload,t.* FROM database_event_targets t JOIN database_events e USING(instance_key,event_key)
            WHERE t.target=$target AND e.event_time>=$from AND e.event_time<=$to
            ORDER BY e.event_time,e.event_key,t.collector LIMIT $limit
            """,("$target",target),("$from",Time(from)),("$to",Time(to)),("$limit",limit))
            .Select(r=>(new StoredDatabaseEvent(JsonSerializer.Deserialize<DatabaseEvent>((string)r["payload"]!,Wire.Json)!,
                (string)r["instance_key"]!,(string)r["collector"]!,DateTimeOffset.Parse((string)r["collected_at"]!),DateTimeOffset.Parse((string)r["received_at"]!)),(string)r["endpoint"]!)).ToList();
    }
    public object[] Coverage(string target,DateTimeOffset from,DateTimeOffset to)
    {
        using var db=Open();
        return ControlStore.Rows(db,null,"""
            SELECT * FROM (SELECT *,ROW_NUMBER() OVER(PARTITION BY collector,instance_key,source ORDER BY collected_at DESC) n
            FROM database_source_coverage WHERE target=$t AND collected_at>=$from AND collected_at<=$to) WHERE n=1
            """,("$t",target),("$from",Time(from)),("$to",Time(to)))
            .Select(r=>(object)new{collector=r["collector"],instanceKey=r["instance_key"],collectedAt=r["collected_at"],coverage=JsonSerializer.Deserialize<DatabaseSourceCoverage>((string)r["payload"]!,Wire.Json)}).ToArray();
    }
    public void Cleanup(DateTimeOffset now)
    {
        using var db=Open();using var tx=db.BeginTransaction();
        ControlStore.Run(db,tx,"DELETE FROM database_event_targets WHERE (instance_key,event_key) IN (SELECT instance_key,event_key FROM database_events WHERE event_time<$cut); DELETE FROM database_events WHERE event_time<$cut; DELETE FROM database_source_coverage WHERE collected_at<$cut; DELETE FROM database_event_receipts WHERE received_at<$receipts;",("$cut",Time(now.AddDays(-30))),("$receipts",Time(now.AddDays(-2))));tx.Commit();
    }
}
