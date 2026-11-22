using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

if(args.Length!=2 || args[0]!="--run") { Console.Error.WriteLine("Usage: DBMonitor.PerfTest --run config.json"); return 2; }
var cfg=JsonSerializer.Deserialize<Settings>(File.ReadAllText(args[1]))!;
if(!Regex.IsMatch(cfg.RunId,"^[0-9]{8}_[0-9]{6}$") || cfg.SourceRunId!="20261025_050127" || !Path.IsPathFullyQualified(cfg.OutputDirectory)) throw new ArgumentException("Invalid lab configuration");
if(cfg.DataSource is not null && (cfg.DataSource!="tcp:192.0.2.20,1433" || cfg.CapacityOnly || cfg.SecondaryGuardPath is null || !Path.IsPathFullyQualified(cfg.SecondaryGuardPath))) throw new ArgumentException("Invalid public lab endpoint or missing secondary guard");
if(cfg.DataSource is null && cfg.SecondaryGuardPath is not null) throw new ArgumentException("External secondary guard requires public mode");
Directory.CreateDirectory(cfg.OutputDirectory);
using var runLock=new FileStream(Path.Combine(cfg.OutputDirectory,"run.lock"),FileMode.CreateNew,FileAccess.Write,FileShare.Read);
using var log=new StreamWriter(new FileStream(Path.Combine(cfg.OutputDirectory,"events.jsonl"),FileMode.CreateNew,FileAccess.Write,FileShare.Read)){AutoFlush=true};
using var stop=new CancellationTokenSource(TimeSpan.FromMinutes(20));
return await new Workload(cfg,log,stop).Run();

sealed record Settings(string RunId,string SourceRunId,string OutputDirectory,bool CapacityOnly=false,string? DataSource=null,string? SecondaryGuardPath=null);
sealed class Workload(Settings cfg,StreamWriter log,CancellationTokenSource stop)
{
    string phase="preflight",backupDirectory="";
    readonly object gate=new();
    long scans,updates,inserts,hashes,deadlocks,lockTimeouts,queryTimeouts,waiters;
    int backups;
    long baselineDeadlocks;
    const long CapacityBytes=4L*1024*1024*1024;
    const long CapacityRows=(CapacityBytes+7899)/7900;
    CancellationToken Stop=>stop.Token;
    string Source=>"dbo.DBMonitor_Payload_"+cfg.SourceRunId;
    string Probe=>"dbo.DBMonitor_PerfProbe_"+cfg.RunId;
    string WriteTable=>"dbo.DBMonitor_PerfWrite_"+cfg.RunId;
    string App=>"DBMonitor.PerfTest/"+cfg.RunId+"/";
    void Event(string kind,object? data=null){lock(gate) log.WriteLine(JsonSerializer.Serialize(new{time=DateTimeOffset.UtcNow,phase,kind,data}));}
    long InsertedBytes=>cfg.CapacityOnly?Math.Min(Interlocked.Read(ref inserts)*7900,CapacityBytes):Interlocked.Read(ref inserts)*7900;
    object Counts()=>new{scans=Interlocked.Read(ref scans),updateBatches=Interlocked.Read(ref updates),insertedRows=Interlocked.Read(ref inserts),insertedPayloadBytes=InsertedBytes,hashQueries=Interlocked.Read(ref hashes),deadlocks=Interlocked.Read(ref deadlocks),lockTimeouts=Interlocked.Read(ref lockTimeouts),queryTimeouts=Interlocked.Read(ref queryTimeouts),completedBlockedRequests=Interlocked.Read(ref waiters),logBackups=backups};
    async Task<SqlConnection> Open(string role,CancellationToken token,bool secondary=false)
    {
        var c=new SqlConnection(new SqlConnectionStringBuilder{DataSource=secondary?"tcp:EXAMPLE-SQL-02.example.invalid,1433":cfg.DataSource??"lpc:.",InitialCatalog=secondary?"master":"DBTEST",IntegratedSecurity=true,Encrypt=SqlConnectionEncryptOption.Mandatory,TrustServerCertificate=true,ConnectTimeout=10,Pooling=false,ApplicationName=App+role}.ConnectionString);
        try{await c.OpenAsync(token);return c;}catch{await c.DisposeAsync();throw;}
    }
    static async Task<int> Exec(SqlConnection c,string sql,CancellationToken token,int timeout=60,params (string,object)[] values)
    {
        using var cmd=c.CreateCommand();cmd.CommandText=sql;cmd.CommandTimeout=timeout;
        foreach(var(k,v) in values)cmd.Parameters.AddWithValue(k,v);
        return await cmd.ExecuteNonQueryAsync(token);
    }
    static async Task<List<Dictionary<string,object?>>> Rows(SqlConnection c,string sql,CancellationToken token,int timeout=30)
    {
        using var cmd=c.CreateCommand();cmd.CommandText=sql;cmd.CommandTimeout=timeout;
        await using var r=await cmd.ExecuteReaderAsync(token);List<Dictionary<string,object?>> rows=[];
        do{while(await r.ReadAsync(token)){var row=new Dictionary<string,object?>();for(var i=0;i<r.FieldCount;i++)row[r.GetName(i)]=r.IsDBNull(i)?null:r.GetValue(i);rows.Add(row);}}while(await r.NextResultAsync(token));return rows;
    }
    async Task Guard(SqlConnection c,CancellationToken token)
    {
        if(File.Exists(Path.Combine(cfg.OutputDirectory,"STOP")))throw new InvalidOperationException("Operator STOP");
        var state=await Rows(c,"""
            SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ServerName')) server_name,state_desc,recovery_model_desc,is_read_only,sys.fn_hadr_is_primary_replica(N'DBTEST') is_primary FROM sys.databases WHERE database_id=DB_ID();
            SELECT MIN(v.available_bytes) free_bytes FROM sys.master_files f CROSS APPLY sys.dm_os_volume_stats(f.database_id,f.file_id) v WHERE f.database_id IN(1,2,DB_ID());
            SELECT available_physical_memory_kb available_kb FROM sys.dm_os_sys_memory;
            SELECT used_log_space_in_bytes used_log FROM sys.dm_db_log_space_usage;
            """,token);
        if(!string.Equals((string?)state[0]["server_name"],"EXAMPLE-SQL-01",StringComparison.OrdinalIgnoreCase)||(string?)state[0]["state_desc"]!="ONLINE"||(string?)state[0]["recovery_model_desc"]!="FULL"||Convert.ToBoolean(state[0]["is_read_only"])||Convert.ToInt32(state[0]["is_primary"])!=1)throw new InvalidOperationException("DBTEST target/primary state changed");
        if(Convert.ToInt64(state[1]["free_bytes"])<8L*1024*1024*1024||Convert.ToInt64(state[2]["available_kb"])<512*1024||Convert.ToInt64(state[3]["used_log"])>4L*1024*1024*1024)throw new InvalidOperationException("Disk/memory/log reserve reached");
        var ag=await Rows(c,"SELECT is_local,synchronization_health_desc,is_suspended,log_send_queue_size,redo_queue_size FROM sys.dm_hadr_database_replica_states WHERE database_id=DB_ID();",token);
        if(ag.Count<2||ag.Any(r=>(string?)r["synchronization_health_desc"]!="HEALTHY"||Convert.ToBoolean(r["is_suspended"])||Convert.ToInt64(r["log_send_queue_size"]??0)>512*1024||Convert.ToInt64(r["redo_queue_size"]??0)>512*1024))throw new InvalidOperationException("AG health/queue guard reached");
        List<Dictionary<string,object?>> volumes;
        if(cfg.SecondaryGuardPath is not null)
        {
            var sample=SecondaryStorageGuard.Read(cfg.SecondaryGuardPath,DateTimeOffset.UtcNow);
            volumes=[new(){{"server_name",sample.ServerName}}];
            volumes.AddRange(sample.Volumes.Select(v=>new Dictionary<string,object?>{{"name",v.Name},{"free_bytes",v.FreeBytes},{"observed_at",sample.ObservedAt}}));
        }
        else
        {
            await using var secondary=await Open("guard-secondary",token,true);
            volumes=await Rows(secondary,"SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ServerName')) server_name; SELECT f.name,v.available_bytes free_bytes FROM sys.master_files f CROSS APPLY sys.dm_os_volume_stats(f.database_id,f.file_id) v WHERE f.database_id=DB_ID(N'DBTEST');",token);
            if(!string.Equals((string?)volumes[0]["server_name"],"EXAMPLE-SQL-02",StringComparison.OrdinalIgnoreCase)||volumes.Count<3||volumes.Skip(1).Any(r=>Convert.ToInt64(r["free_bytes"])<8L*1024*1024*1024))throw new InvalidOperationException("Secondary disk guard reached");
        }
        Event("guard",new{state,ag,secondary=volumes});
    }
    async Task Backup(SqlConnection c,CancellationToken token)
    {
        var file=Path.Combine(backupDirectory,$"DBMonitor_PerfTest_{cfg.RunId}_{++backups:D4}.trn");
        using(var exists=c.CreateCommand())
        {
            exists.CommandText="SELECT file_exists FROM sys.dm_os_file_exists(@path);";exists.CommandTimeout=15;exists.Parameters.AddWithValue("@path",file);
            if(Convert.ToBoolean(await exists.ExecuteScalarAsync(token)))throw new InvalidOperationException("Backup already exists on SQL Server");
        }
        await Exec(c,"BACKUP LOG [DBTEST] TO DISK=@path WITH COMPRESSION,CHECKSUM;",token,180,("@path",file));Event("log_backup",new{file});
    }
    async Task Prepare()
    {
        await using var c=await Open("prepare",Stop);
        Event("client_connection",new{endpoint=cfg.DataSource??"lpc:.",clientHost=Environment.MachineName,details=await Rows(c,"SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ServerName')) server_name,HOST_NAME() client_host,ORIGINAL_LOGIN() login_name,auth_scheme,encrypt_option,net_transport,local_net_address,local_tcp_port,client_net_address FROM sys.dm_exec_connections WHERE session_id=@@SPID;",Stop)});
        var existing=await Rows(c,"SELECT COUNT(*) n FROM sys.dm_exec_sessions WHERE program_name LIKE 'DBMonitor.PerfTest/%' AND session_id<>@@SPID;",Stop);
        if(Convert.ToInt32(existing[0]["n"])!=0)throw new InvalidOperationException("Another performance workload session exists");
        await Guard(c,Stop);
        var owned=await Rows(c,$"SELECT CONVERT(nvarchar(128),value) run_id FROM sys.extended_properties WHERE major_id=OBJECT_ID(N'{Source}') AND minor_id=0 AND class=1 AND name=N'DBMonitor.TestRun'; SELECT SUM(row_count) rows FROM sys.dm_db_partition_stats WHERE object_id=OBJECT_ID(N'{Source}') AND index_id=1; SELECT cntr_value total FROM sys.dm_os_performance_counters WHERE counter_name='Number of Deadlocks/sec' AND instance_name='_Total'; SELECT CONVERT(nvarchar(256),SERVERPROPERTY('InstanceDefaultBackupPath')) backup_path; SELECT COUNT(*) n FROM msdb.dbo.backupset WHERE database_name=N'DBTEST' AND type='D' AND is_copy_only=0 AND backup_finish_date IS NOT NULL;",Stop);
        if(owned.Count!=5||(string?)owned[0]["run_id"]!=cfg.SourceRunId||Convert.ToInt64(owned[1]["rows"])!=2718334||Convert.ToInt32(owned[4]["n"])<1)throw new InvalidOperationException("Existing lab data/full backup mismatch");
        baselineDeadlocks=Convert.ToInt64(owned[2]["total"]);backupDirectory=(string)owned[3]["backup_path"]!;
        if(!backupDirectory.StartsWith("C:\\",StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Unexpected backup location");
        await Exec(c,$"""
            SET XACT_ABORT ON;
            IF OBJECT_ID(N'{Probe}') IS NOT NULL OR OBJECT_ID(N'{WriteTable}') IS NOT NULL THROW 51000,'Objects already exist',1;
            BEGIN TRAN;
            CREATE TABLE {Probe}(Id int NOT NULL PRIMARY KEY,Revision int NOT NULL);
            INSERT {Probe} VALUES(1,0),(2,0),(3,0);
            CREATE TABLE {WriteTable}(Id int NOT NULL PRIMARY KEY,Payload varbinary(7900) NOT NULL);
            EXEC sys.sp_addextendedproperty @name=N'DBMonitor.TestRun',@value=N'{cfg.RunId}',@level0type=N'SCHEMA',@level0name=N'dbo',@level1type=N'TABLE',@level1name=N'DBMonitor_PerfProbe_{cfg.RunId}';
            EXEC sys.sp_addextendedproperty @name=N'DBMonitor.TestRun',@value=N'{cfg.RunId}',@level0type=N'SCHEMA',@level0name=N'dbo',@level1type=N'TABLE',@level1name=N'DBMonitor_PerfWrite_{cfg.RunId}';
            COMMIT;
            """,Stop);
        Event("prepared",new{Source,Probe,WriteTable,baselineDeadlocks});await Backup(c,Stop);
    }
    async Task Observe(CancellationToken token)
    {
        try{await using var c=await Open("observer",token);while(!token.IsCancellationRequested){await Guard(c,token);Event("progress",Counts());await Task.Delay(15000,token);}}
        catch(OperationCanceledException)when(token.IsCancellationRequested){}
        catch(Exception e){Event("guard_stop",e.Message);await stop.CancelAsync();}
    }
    async Task Blocking()
    {
        phase="blocking_and_timeouts";Event("stage_start",new{seconds=150,blockingWaiters=2});
        await using var holder=await Open("sleeping-blocker",Stop);
        await using var tx=(SqlTransaction)await holder.BeginTransactionAsync(Stop);
        using(var cmd=holder.CreateCommand()){cmd.Transaction=tx;cmd.CommandText=$"UPDATE {Probe} WITH(ROWLOCK) SET Revision=Revision+1 WHERE Id=3;";await cmd.ExecuteNonQueryAsync(Stop);}
        Event("blocker_holding",new{session=holder.ServerProcessId});
        async Task Waiter(int number)
        {
            await using var c=await Open("blocked-reader-"+number,Stop);
            var sw=Stopwatch.StartNew();await Rows(c,$"SELECT Id,Revision FROM {Probe} WITH(READCOMMITTEDLOCK) WHERE Id=3;",Stop,210);
            Interlocked.Increment(ref waiters);Event("blocked_reader_released",new{number,elapsedSeconds=sw.Elapsed.TotalSeconds});
        }
        async Task TimeoutProbe(bool commandTimeout)
        {
            await using var c=await Open(commandTimeout?"client-timeout":"lock-timeout",Stop);
            try{await Exec(c,$"SET LOCK_TIMEOUT {(commandTimeout?-1:3000)}; SELECT Id,Revision FROM {Probe} WITH(READCOMMITTEDLOCK) WHERE Id=3;",Stop,commandTimeout?5:20);throw new InvalidOperationException("Expected timeout did not occur");}
            catch(SqlException e)when(commandTimeout&&e.Number==-2){Interlocked.Increment(ref queryTimeouts);Event("client_query_timeout",new{number=e.Number,meaning="Client command timeout, not disk timeout"});}
            catch(SqlException e)when(!commandTimeout&&e.Number==1222){Interlocked.Increment(ref lockTimeouts);Event("lock_timeout",new{number=e.Number});}
        }
        var readers=new[]{Waiter(1),Waiter(2)};
        try{await Task.WhenAll(TimeoutProbe(true),TimeoutProbe(false),Task.Delay(150000,Stop));}
        finally{await tx.RollbackAsync(CancellationToken.None);try{await Task.WhenAll(readers);}catch when(Stop.IsCancellationRequested){}}
        Event("stage_end",Counts());
    }
    async Task Throttle(SqlConnection c,CancellationToken token)
    {
        while(!token.IsCancellationRequested)
        {
            var queue=await Rows(c,"SELECT COALESCE(MAX(redo_queue_size),0) redo_kib,COALESCE(MAX(log_send_queue_size),0) send_kib FROM sys.dm_hadr_database_replica_states WHERE database_id=DB_ID() AND is_local=0;",token);
            if(Convert.ToInt64(queue[0]["redo_kib"])<=128*1024&&Convert.ToInt64(queue[0]["send_kib"])<=128*1024)return;
            Event("write_throttle",queue);await Task.Delay(4000,token);
        }
    }
    async Task Scan(string role,CancellationToken token)
    {
        await using var c=await Open(role,token);
        while(!token.IsCancellationRequested){await Rows(c,$"SELECT COUNT_BIG(*) n,CHECKSUM_AGG(BINARY_CHECKSUM(Payload)) checksum_value FROM {Source} WITH(READUNCOMMITTED) OPTION(MAXDOP 1);",token,420);Interlocked.Increment(ref scans);await Task.Delay(100,token);}
    }
    async Task Hash(CancellationToken token)
    {
        await using var c=await Open("hash-compute",token);
        while(!token.IsCancellationRequested){await Exec(c,$"SELECT CHECKSUM_AGG(BINARY_CHECKSUM(HASHBYTES('SHA2_512',Payload))) digest FROM {Source} WITH(READUNCOMMITTED) WHERE Id BETWEEN 1 AND 8192 OPTION(MAXDOP 1);",token,120);Interlocked.Increment(ref hashes);await Task.Delay(150,token);}
    }
    async Task Update(CancellationToken token)
    {
        await using var c=await Open("range-update",token);
        while(!token.IsCancellationRequested){await Throttle(c,token);var id=Random.Shared.NextInt64(20000,2717000);await Exec(c,$"SET XACT_ABORT ON;SET LOCK_TIMEOUT 10000;UPDATE {Source} SET Revision=Revision+1 WHERE Id BETWEEN @id AND @id+255 OPTION(MAXDOP 1);",token,60,("@id",id));Interlocked.Increment(ref updates);await Task.Delay(200,token);}
    }
    async Task Insert(CancellationToken token)
    {
        await using var c=await Open("batch-insert",token);
        while(inserts<32768&&!token.IsCancellationRequested)
        {
            await Throttle(c,token);
            var count=await Exec(c,$"""
                SET XACT_ABORT ON;SET LOCK_TIMEOUT 10000;
                INSERT {WriteTable}(Id,Payload) SELECT CONVERT(int,Id),Payload FROM {Source} WHERE Id BETWEEN @first AND @first+127 OPTION(MAXDOP 1);
                """,token,60,("@first",inserts+1));
            if(count!=128)throw new InvalidOperationException("Unexpected insert count");Interlocked.Add(ref inserts,count);await Task.Delay(1000,token);
        }
    }
    async Task MaintainLog(CancellationToken token)
    {
        await using var c=await Open("log-maintenance",token);
        while(!token.IsCancellationRequested){await Task.Delay(60000,token);await Exec(c,"CHECKPOINT;",token,120);await Backup(c,token);}
    }
    async Task FillCapacity()
    {
        phase="capacity_insert_4gib";Event("stage_start",new{CapacityBytes,CapacityRows});await using var c=await Open("capacity-insert",Stop);long sinceBackup=0;
        while(inserts<CapacityRows)
        {
            await Throttle(c,Stop);
            var take=Math.Min(8000,CapacityRows-inserts);
            var count=await Exec(c,$"""
                SET XACT_ABORT ON;SET LOCK_TIMEOUT 10000;
                INSERT {WriteTable}(Id,Payload)
                SELECT CONVERT(int,Id),SUBSTRING(Payload,1,CASE WHEN Id=@total THEN @last ELSE 7900 END)
                FROM {Source} WHERE Id BETWEEN @first AND @first+@take-1 OPTION(MAXDOP 1);
                """,Stop,120,("@first",inserts+1),("@take",take),("@total",CapacityRows),("@last",CapacityBytes-(CapacityRows-1)*7900));
            if(count!=take)throw new InvalidOperationException("Capacity insert count mismatch");Interlocked.Add(ref inserts,count);sinceBackup+=count*7900;
            if(sinceBackup>=512L*1024*1024){await Backup(c,Stop);sinceBackup=0;}
            await Task.Delay(200,Stop);
        }
        await Exec(c,"CHECKPOINT;",Stop,120);await Backup(c,Stop);Event("stage_end",Counts());
    }
    async Task Deadlock(CancellationToken token)
    {
        await using var a=await Open("deadlock-a",token);await using var b=await Open("deadlock-b",token);
        while(!token.IsCancellationRequested)
        {
            await using var ta=(SqlTransaction)await a.BeginTransactionAsync(token);await using var tb=(SqlTransaction)await b.BeginTransactionAsync(token);
            async Task Step(SqlConnection c,SqlTransaction t,int id){using var cmd=c.CreateCommand();cmd.Transaction=t;cmd.CommandTimeout=20;cmd.CommandText=$"SET DEADLOCK_PRIORITY LOW;UPDATE {Probe} WITH(ROWLOCK) SET Revision=Revision+1 WHERE Id={id};";await cmd.ExecuteNonQueryAsync(token);}
            async Task Rollback(SqlTransaction t){try{await t.RollbackAsync(CancellationToken.None);}catch(InvalidOperationException){}}
            try
            {
                await Step(a,ta,1);await Step(b,tb,2);
                async Task Cross(SqlConnection c,SqlTransaction t,int id){try{await Step(c,t,id);await Rollback(t);}catch(SqlException e)when(e.Number==1205){Interlocked.Increment(ref deadlocks);Event("deadlock_victim",new{number=1205,session=c.ServerProcessId});}}
                await Task.WhenAll(Cross(a,ta,2),Cross(b,tb,1));
            }
            finally{await Rollback(ta);await Rollback(tb);}
            await Task.Delay(10000,token);
        }
    }
    async Task Mixed()
    {
        phase="mixed_io_compute_deadlocks";Event("stage_start",new{seconds=360,scanWorkers=2,updateWorkers=1,insertWorkers=1,computeWorkers=1,deadlockSessions=2,maxDop=1});
        using var stage=CancellationTokenSource.CreateLinkedTokenSource(Stop);stage.CancelAfter(TimeSpan.FromSeconds(360));
        async Task Worker(Func<CancellationToken,Task> action)
        {
            try{await action(stage.Token);}catch(OperationCanceledException)when(stage.IsCancellationRequested){}catch(SqlException)when(stage.IsCancellationRequested){}
            catch(Exception e){Event("worker_error",new{type=e.GetType().Name,e.Message});await stop.CancelAsync();}
        }
        await Task.WhenAll(Worker(t=>Scan("full-scan-a",t)),Worker(t=>Scan("full-scan-b",t)),Worker(Hash),Worker(Update),Worker(Insert),Worker(Deadlock),Worker(MaintainLog));
        Stop.ThrowIfCancellationRequested();Event("stage_end",Counts());
        await using var c=await Open("final-checkpoint",Stop);await Exec(c,"CHECKPOINT;",Stop,120);await Backup(c,Stop);
    }
    public async Task<int> Run()
    {
        var success=false;string? error=null;Task? observer=null;using var observeStop=CancellationTokenSource.CreateLinkedTokenSource(Stop);
        try
        {
            Event("run_start",new{cfg.RunId,Source,cfg.CapacityOnly,maxMinutes=20});await Prepare();observer=Observe(observeStop.Token);
            if(cfg.CapacityOnly)await FillCapacity();else{await Blocking();await Mixed();}
            phase="verify";await using var c=await Open("verify",Stop);
            var result=await Rows(c,$"SELECT COUNT_BIG(*) rows,COALESCE(SUM(CONVERT(bigint,DATALENGTH(Payload))),0) payload_bytes FROM {WriteTable} OPTION(MAXDOP 1);SELECT Id,Revision FROM {Probe};SELECT cntr_value deadlock_total FROM sys.dm_os_performance_counters WHERE counter_name='Number of Deadlocks/sec' AND instance_name='_Total';SELECT SUM(row_count) source_rows FROM sys.dm_db_partition_stats WHERE object_id=OBJECT_ID(N'{Source}') AND index_id=1;",Stop,120);
            Event("verification",result);
            if(Convert.ToInt64(result[0]["rows"])!=inserts||Convert.ToInt64(result[0]["payload_bytes"])!=InsertedBytes||result.Where(r=>r.ContainsKey("Revision")).Any(r=>Convert.ToInt32(r["Revision"])!=0)||Convert.ToInt64(result[^1]["source_rows"])!=2718334)throw new InvalidOperationException("Data verification failed");
            if(cfg.CapacityOnly?InsertedBytes!=CapacityBytes:deadlocks<1||scans<1||updates<1||inserts<1||hashes<1||lockTimeouts!=1||queryTimeouts!=1||waiters!=2)throw new InvalidOperationException("Workload evidence verification failed");
            phase="cooldown";Event("stage_start",new{seconds=150});await Task.Delay(150000,Stop);success=true;
        }
        catch(Exception e){error=e.Message;Event("run_error",new{type=e.GetType().Name,e.Message});}
        finally
        {
            await observeStop.CancelAsync();if(observer is not null)await observer;
            phase="finished";var result=new{completedAt=DateTimeOffset.UtcNow,success,error,Source,Probe,WriteTable,baselineDeadlocks,counts=Counts()};
            File.WriteAllText(Path.Combine(cfg.OutputDirectory,"result.json"),JsonSerializer.Serialize(result,new JsonSerializerOptions{WriteIndented=true}));Event("run_end",result);
        }
        return success?0:1;
    }
}
