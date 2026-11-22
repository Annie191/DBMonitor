using DBMonitor.Contracts;
using DBMonitor.Infrastructure;
using Microsoft.Data.Sqlite;
namespace DBMonitor.Portal;

// A cursor and the previous sample for each target commit with its conditions.
// Processing one target never advances another target's trigger/recovery count.
public sealed class FleetAlertWorker(PortalSettings settings,AlertStore store,AlertEngine engine,DiagnosticLog log):BackgroundService
{
    SqliteConnection Open(){var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=settings.DatabasePath,Mode=SqliteOpenMode.ReadOnly,DefaultTimeout=10}.ToString());db.Open();return db;}
    protected override async Task ExecuteAsync(CancellationToken cancel)
    {
        var started=DateTimeOffset.UtcNow;var cleaned=DateTimeOffset.MinValue;var freshnessResumeAfter=DateTimeOffset.MinValue;
        while(!cancel.IsCancellationRequested)
        {
            try
            {
                var license=settings.LicenseStatus();
                if(!license.Allowed){store.SetMeta("engine_pause_reason",license.Reason);store.SetMeta("engine_error","");store.SetMeta("engine_tick",AlertJson.Time(DateTimeOffset.UtcNow));await Task.Delay(TimeSpan.FromSeconds(15),cancel);continue;}
                if(!string.IsNullOrEmpty(store.Meta("engine_pause_reason"))){freshnessResumeAfter=DateTimeOffset.UtcNow.AddSeconds(180);store.SetMeta("engine_pause_reason","");}
                using var db=Open();
                if(store.Meta("fleet_cursor") is null)
                {
                    var legacy=store.Meta("cursor") is string c?AlertJson.Read<AlertCursor>(c):null;
                    var seq=legacy is null?0:Convert.ToInt64(ControlStore.Rows(db,null,"SELECT COALESCE(MAX(seq),0) n FROM canonical_samples WHERE observed_at<=$time",("$time",legacy.Time))[0]["n"]);
                    var previous=store.Meta("previous_batch") is string b?AlertJson.Read<SampleBatch>(b).Targets:[];
                    var meta=previous.ToDictionary(t=>"fleet_previous_"+t.Id,t=>AlertJson.Write(t with{SourceCollectorId=settings.CollectorId}));meta["fleet_cursor"]=seq.ToString();
                    store.Apply([],DateTimeOffset.UtcNow,false,metadata:meta);
                }
                var cursor=long.Parse(store.Meta("fleet_cursor")!);
                var rules=store.Rules();
                var count=0;
                using(var command=db.CreateCommand())
                {
                    command.CommandText="SELECT seq,payload FROM canonical_samples WHERE seq>$seq ORDER BY seq LIMIT 300";
                    command.Parameters.AddWithValue("$seq",cursor);
                    using var reader=command.ExecuteReader();
                    while(reader.Read())
                    {
                    cancel.ThrowIfCancellationRequested();count++;
                    var sequence=reader.GetInt64(0);
                    var target=AlertJson.Read<TargetSnapshot>(reader.GetString(1));
                    var prior=store.Meta("fleet_previous_"+target.Id) is string p?AlertJson.Read<TargetSnapshot>(p):null;
                    var batch=new SampleBatch(1,Guid.Empty,"@fleet","live",target.ObservedAt,[target]);
                    var previous=prior is null?null:new SampleBatch(1,Guid.Empty,"@fleet","live",prior.ObservedAt,[prior]);
                    var current=target.ObservedAt>=DateTimeOffset.UtcNow.AddSeconds(-180)&&target.ObservedAt<=DateTimeOffset.UtcNow.AddSeconds(30);
                    if(store.Meta("coverage_start") is null)store.SetMeta("coverage_start",AlertJson.Time(target.ObservedAt));
                    store.Apply(engine.Evaluate(batch,previous,rules,target.Id),target.ObservedAt,current,contextBatch:batch,
                        metadata:new(){["fleet_cursor"]=sequence.ToString()!,["fleet_previous_"+target.Id]=AlertJson.Write(target)});
                    }
                }
                if(count==300)continue;
                var latest=ControlStore.Rows(db,null,"SELECT payload FROM selected_sources").Select(r=>AlertJson.Read<TargetSnapshot>((string)r["payload"]!)).Where(t=>settings.ActiveTargets.Any(e=>e.Id==t.Id&&e.Endpoint.Equals(t.Endpoint,StringComparison.OrdinalIgnoreCase))).ToList();
                if(DateTimeOffset.UtcNow>=freshnessResumeAfter&&(latest.Count>0||DateTimeOffset.UtcNow-started>TimeSpan.FromSeconds(180)))
                {
                    var now=DateTimeOffset.UtcNow;var batch=new SampleBatch(1,Guid.Empty,"@fleet","live",now,latest);
                    store.Apply(engine.Freshness(batch,now,rules.Single(r=>r.Id=="stale").Threshold),now,true);
                }
                store.SetMeta("engine_error","");store.SetMeta("engine_tick",AlertJson.Time(DateTimeOffset.UtcNow));
                if(DateTimeOffset.UtcNow-cleaned>TimeSpan.FromHours(1)){store.Cleanup(DateTimeOffset.UtcNow);settings.Control!.Cleanup();cleaned=DateTimeOffset.UtcNow;}
            }
            catch(Exception e) when(!cancel.IsCancellationRequested){log.Emit("alert_engine_failed","error",fields:[("errorType",e.GetType().Name)]);try{store.SetMeta("engine_error","告警计算失败："+e.GetType().Name);}catch(Exception){}}
            await Task.Delay(TimeSpan.FromSeconds(5),cancel);
        }
    }
}
