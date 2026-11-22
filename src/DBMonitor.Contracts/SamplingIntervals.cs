namespace DBMonitor.Contracts;

// Query observation times travel with cached values; a new heartbeat is not a new SQL observation.
public sealed record SamplingIntervals(int PerformanceSeconds=15, int StateSeconds=60, int InventorySeconds=300)
{
    public static SamplingIntervals FromLegacyInterval(int seconds) => new(15,Math.Clamp(seconds,15,120),300);
    public int ForQuery(string name) => name switch {
        "databases" or "volume_capacity" or "deadlock_reports" or "backup_inventory" or "backup_history" or "backup_jobs" => StateSeconds,
        "auth" or "listeners" => InventorySeconds,
        _ => PerformanceSeconds
    };
    public bool Valid => PerformanceSeconds==15 && StateSeconds is >=15 and <=120 && InventorySeconds==300;
    public static bool Usable(TargetSnapshot target, QueryResult query)
    {
        if(query.Status!="ok")return false;
        if(query.ObservedAt is not { } time)return true; // Legacy complete snapshots.
        var interval=(target.Sampling is {Valid:true} profile?profile:new SamplingIntervals()).ForQuery(query.Name);
        return time<=target.ObservedAt.AddSeconds(30) && time>=target.ObservedAt.AddSeconds(-Math.Max(45,interval*2));
    }
}
