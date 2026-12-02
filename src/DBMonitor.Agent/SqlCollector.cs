using System.Diagnostics;
using DBMonitor.Contracts;
using Microsoft.Data.SqlClient;

namespace DBMonitor.Agent;

public sealed class SqlCollector : IDatabaseCollector
{
    public string DatabaseType=>"sqlserver";
    // Fixed read-only queries. Diagnostic SQL text is bounded and sanitized.
    private static readonly (string Name, string Sql)[] Queries = [
        ("identity", "SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ServerName')) server_name, CONVERT(nvarchar(128),SERVERPROPERTY('ComputerNamePhysicalNetBIOS')) physical_host, CONVERT(nvarchar(128),SERVERPROPERTY('ProductVersion')) product_version, CONVERT(nvarchar(128),SERVERPROPERTY('Edition')) edition, CONVERT(int,SERVERPROPERTY('IsHadrEnabled')) is_hadr_enabled, SYSDATETIMEOFFSET() sql_time;"),
        ("auth", "SELECT auth_scheme, encrypt_option, local_net_address, local_tcp_port FROM sys.dm_exec_connections WHERE session_id=@@SPID;"),
        ("instances", "SELECT cpu_count, physical_memory_kb, sqlserver_start_time FROM sys.dm_os_sys_info; SELECT physical_memory_in_use_kb, memory_utilization_percentage FROM sys.dm_os_process_memory;"),
        ("databases", "SELECT TOP (250) database_id,name,state_desc,recovery_model_desc,is_read_only,is_query_store_on FROM sys.databases ORDER BY database_id;"),
        ("ag_replicas", "SELECT TOP (250) ag.name ag_name,ar.group_id,ar.replica_id,ar.replica_server_name,ar.availability_mode_desc,ar.failover_mode_desc,rs.is_local,rs.role_desc,rs.connected_state_desc,rs.synchronization_health_desc FROM sys.availability_replicas ar JOIN sys.availability_groups ag ON ag.group_id=ar.group_id LEFT JOIN sys.dm_hadr_availability_replica_states rs ON rs.replica_id=ar.replica_id;"),
        ("ag_databases", "SELECT TOP (250) drs.group_id,drs.replica_id,drs.group_database_id,adc.database_name,drs.is_local,drs.is_primary_replica,drs.synchronization_state_desc,drs.synchronization_health_desc,drs.is_suspended,drs.suspend_reason_desc,drs.log_send_queue_size,drs.log_send_rate,drs.redo_queue_size,drs.redo_rate,drs.last_commit_time FROM sys.dm_hadr_database_replica_states drs LEFT JOIN sys.availability_databases_cluster adc ON adc.group_id=drs.group_id AND adc.group_database_id=drs.group_database_id;"),
        ("listeners", "SELECT TOP (100) group_id,listener_id,dns_name,port FROM sys.availability_group_listeners;"),
        ("blocking", "SELECT TOP (50) r.session_id,r.blocking_session_id,r.database_id,r.command,r.status,r.wait_type,r.wait_time,r.total_elapsed_time,r.cpu_time,r.logical_reads FROM sys.dm_exec_requests r JOIN sys.dm_exec_sessions s ON s.session_id=r.session_id WHERE s.is_user_process=1 AND r.session_id<>@@SPID AND s.program_name NOT LIKE N'DBMonitor.Agent%' AND r.command NOT LIKE 'BACKUP%' AND r.command NOT LIKE 'RESTORE%' ORDER BY r.total_elapsed_time DESC;"),
        ("file_io_counters", "SELECT TOP (250) database_id,file_id,DB_NAME(database_id) database_name,num_of_reads,num_of_writes,num_of_bytes_read,num_of_bytes_written,io_stall_read_ms,io_stall_write_ms FROM sys.dm_io_virtual_file_stats(NULL,NULL);"),
        ("performance_counters", "SELECT TOP (250) object_name,counter_name,instance_name,cntr_value,cntr_type FROM sys.dm_os_performance_counters WHERE counter_name IN ('Batch Requests/sec','User Connections','Page life expectancy','SQL Compilations/sec','Transactions/sec') OR (counter_name='Number of Deadlocks/sec' AND instance_name='_Total');"),
        ("io_waits", "SELECT TOP(50) r.session_id,r.database_id,DB_NAME(r.database_id) database_name,r.command,r.status,r.wait_type,r.wait_time,r.total_elapsed_time,r.blocking_session_id FROM sys.dm_exec_requests r JOIN sys.dm_exec_sessions s ON s.session_id=r.session_id WHERE s.is_user_process=1 AND r.session_id<>@@SPID AND s.program_name NOT LIKE N'DBMonitor.Agent%' AND r.wait_type IN ('WRITELOG','LOGBUFFER','IO_COMPLETION','ASYNC_IO_COMPLETION','PAGEIOLATCH_SH','PAGEIOLATCH_EX','PAGEIOLATCH_UP') ORDER BY r.wait_time DESC;"),
        ("io_pending", "SELECT COUNT_BIG(*) pending_count,COALESCE(MAX(io_pending_ms_ticks),0) oldest_pending_ms FROM sys.dm_io_pending_io_requests WHERE io_pending=1;"),
        ("session_context", ContextQueries.Sessions),
        ("deadlock_reports", ContextQueries.Deadlocks),
        ("volume_capacity", "SELECT TOP(100) v.volume_mount_point,v.logical_volume_name,v.file_system_type,MIN(v.total_bytes) total_bytes,MIN(v.available_bytes) available_bytes,COUNT_BIG(*) database_file_count FROM sys.master_files f CROSS APPLY sys.dm_os_volume_stats(f.database_id,f.file_id) v GROUP BY v.volume_mount_point,v.logical_volume_name,v.file_system_type ORDER BY v.volume_mount_point;"),
        ("backup_running", BackupQueries.Running),
        ("backup_inventory", BackupQueries.Inventory),
        ("backup_history", BackupQueries.History),
        ("backup_jobs", BackupQueries.Jobs)
    ];

    readonly ISqlQuerySessionFactory factory;
    readonly TimeProvider clock;
    readonly System.Collections.Concurrent.ConcurrentDictionary<string,QuerySchedule> schedules=[];
    public SqlCollector():this(new SqlQuerySessionFactory(),TimeProvider.System){}
    public SqlCollector(ISqlQuerySessionFactory factory,TimeProvider clock){this.factory=factory;this.clock=clock;}
    static string Key(SqlTarget target)=>System.Text.Json.JsonSerializer.Serialize(target,Wire.Json);
    public void RetainTargets(IEnumerable<SqlTarget> targets)
    {
        var keys=targets.Select(Key).ToHashSet();
        foreach(var key in schedules.Keys)if(!keys.Contains(key))schedules.TryRemove(key,out _);
    }
    public async Task<TargetSnapshot> Collect(SqlTarget target,CancellationToken cancellation,SamplingIntervals? sampling=null,bool layered=true)
    {
        sampling??=new SamplingIntervals();
        var observed=clock.GetUtcNow();var timer=Stopwatch.StartNew();
        var schedule=schedules.GetOrAdd(Key(target),_=>new QuerySchedule(clock));
        using var budget=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        budget.CancelAfter(TimeSpan.FromSeconds(12));
        ISqlQuerySession session;
        try{session=await factory.Open(target,budget.Token);}
        catch(Exception e) when(!cancellation.IsCancellationRequested)
        {
            schedule.Invalidate();
            return new(target.Id,$"{target.Host}:{target.Port}",target.Kind,false,observed,timer.Elapsed.TotalMilliseconds,
                e is SqlException sql?sql.Number:e is OperationCanceledException?-2:-1,[],Sampling:layered?sampling:null);
        }
        await using var owned=session;
        var connectMs=timer.Elapsed.TotalMilliseconds;
        var results=new List<QueryResult>();
        var queries=Queries.Where(q=>target.Kind!="listener"||q.Name is "identity" or "auth")
            .OrderBy(q=>q.Name=="identity"?0:q.Name=="instances"?1:sampling.ForQuery(q.Name)==15?2:3);
        foreach(var query in queries)
        {
            // Identity and boot time stay fast even though other inventory is slow.
            if(layered&&query.Name!="identity"&&query.Name!="instances"&&sampling.ForQuery(query.Name)>15&&
               schedule.Cached(query.Name,sampling.ForQuery(query.Name)) is { } cached)
            {results.Add(cached);continue;}
            QueryResult result;
            try{result=await session.Execute(query.Name,query.Sql,budget.Token);}
            catch(SqlException e){result=new(query.Name,e.Number is 229 or 297 or 300?"permission_denied":e.Number==-2?"query_timeout":"query_error",e.Number,[]);}
            catch(OperationCanceledException) when(!cancellation.IsCancellationRequested){result=new(query.Name,"collection_timeout",-2,[]);}
            result=schedule.Save(result);results.Add(result);
            if(query.Name=="instances"||target.Kind=="listener"&&query.Name=="identity")
            {
                var identity=results.First(q=>q.Name=="identity");
                if(identity.Status!="ok"||result.Status!="ok")schedule.Invalidate();
                else schedule.Identity(string.Join("|",identity.Rows.SelectMany(row=>row.Where(v=>v.Key is "server_name" or "physical_host").Select(v=>v.Value?.ToString())))+
                    "|"+string.Join("|",result.Rows.Where(row=>row.ContainsKey("sqlserver_start_time")).Select(row=>row["sqlserver_start_time"]?.ToString())));
            }
        }
        return new(target.Id,$"{target.Host}:{target.Port}",target.Kind,true,observed,connectMs,null,results,Sampling:layered?sampling:null);
    }
}
