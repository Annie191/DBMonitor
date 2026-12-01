using DBMonitor.Contracts;

namespace DBMonitor.Agent;

public interface IDatabaseCollector
{
    string DatabaseType { get; }
    void RetainTargets(IEnumerable<SqlTarget> targets);
    Task<TargetSnapshot> Collect(SqlTarget target,CancellationToken cancellation,SamplingIntervals? sampling=null,bool layered=true);
}

public sealed class DatabaseCollector(SqlCollector sql,MySqlCollector mysql) : IDatabaseCollector
{
    public string DatabaseType=>"dispatcher";
    public void RetainTargets(IEnumerable<SqlTarget> targets){var list=targets.ToList();sql.RetainTargets(list.Where(t=>t.DatabaseType=="sqlserver"));mysql.RetainTargets(list.Where(t=>t.DatabaseType=="mysql"));}
    public Task<TargetSnapshot> Collect(SqlTarget target,CancellationToken cancellation,SamplingIntervals? sampling=null,bool layered=true)
        =>target.DatabaseType switch {
            "sqlserver"=>sql.Collect(target,cancellation,sampling,layered),
            "mysql"=>mysql.Collect(target,cancellation,sampling,layered),
            _=>throw new ArgumentException("Unsupported database type.")
        };
}
