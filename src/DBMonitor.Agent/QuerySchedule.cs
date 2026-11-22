using DBMonitor.Contracts;

namespace DBMonitor.Agent;

// One schedule per target endpoint. Failed refreshes replace old successes, never mask them.
public sealed class QuerySchedule(TimeProvider clock)
{
    readonly Dictionary<string,(long Tick,QueryResult Result)> observations=[];
    string? identity;
    public QueryResult? Cached(string name,int intervalSeconds)
    {
        if(!observations.TryGetValue(name,out var previous)||clock.GetElapsedTime(previous.Tick).TotalSeconds>=intervalSeconds)return null;
        return previous.Result;
    }
    public QueryResult Save(QueryResult result)
    {
        result=result with{ObservedAt=clock.GetUtcNow()};
        observations[result.Name]=(clock.GetTimestamp(),result);
        return result;
    }
    public void Identity(string value)
    {
        if(identity!=value)observations.Clear();
        identity=value;
    }
    public void Invalidate(){observations.Clear();identity=null;}
}
