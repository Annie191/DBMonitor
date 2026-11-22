using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

// Explicit lab tool for the user's existing DBTEST. Never invoked by the Agent.
if (args.Length != 2 || args[0] != "--run") { Console.Error.WriteLine("Usage: DBMonitor.DBTest --run <config.json>"); return 2; }
var settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(args[1]))!;
if (!Regex.IsMatch(settings.RunId, "^[0-9]{8}_[0-9]{6}$") || !Path.IsPathFullyQualified(settings.OutputDirectory)) throw new ArgumentException("Invalid run configuration.");
Directory.CreateDirectory(settings.OutputDirectory);
using var runLock = new FileStream(Path.Combine(settings.OutputDirectory,"run.lock"), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
using var log = new StreamWriter(new FileStream(Path.Combine(settings.OutputDirectory,"events.jsonl"),FileMode.CreateNew,FileAccess.Write,FileShare.Read)){AutoFlush=true};
using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(90));
return await new Workload(settings,log,deadline).Run();

sealed record Settings(string RunId,string OutputDirectory,bool Resume=false);
sealed class Workload(Settings settings,StreamWriter log,CancellationTokenSource deadline)
{
    const long TargetBytes = 20L*1024*1024*1024;
    const int PayloadLength = 7900;
    const long TotalRows = (TargetBytes+PayloadLength-1)/PayloadLength;
    readonly object gate = new();
    string phase="preflight",backupDirectory="";
    DateTimeOffset lastSecondaryCheck=DateTimeOffset.MinValue;
    long inserted,deadlocks,scans,updates,queryTimeouts;
    int backups;
    CancellationToken Stop=>deadline.Token;
    string Table=>"dbo.DBMonitor_Payload_"+settings.RunId;
    string Probe=>"dbo.DBMonitor_Deadlock_"+settings.RunId;
    void Event(string kind,object? data=null){lock(gate)log.WriteLine(JsonSerializer.Serialize(new{time=DateTimeOffset.UtcNow,phase,kind,data}));}
    object Counts()=>new{insertedRows=Interlocked.Read(ref inserted),payloadBytes=Math.Min(Interlocked.Read(ref inserted)*PayloadLength,TargetBytes),deadlocks=Interlocked.Read(ref deadlocks),scans=Interlocked.Read(ref scans),updateBatches=Interlocked.Read(ref updates),queryTimeouts=Interlocked.Read(ref queryTimeouts),logBackups=backups};
    async Task<SqlConnection> Open(CancellationToken token,bool secondary=false)
    {
        var c=new SqlConnection(new SqlConnectionStringBuilder{DataSource=secondary?"tcp:EXAMPLE-SQL-02.example.invalid,1433":"lpc:.",InitialCatalog=secondary?"master":"DBTEST",IntegratedSecurity=true,Encrypt=SqlConnectionEncryptOption.Mandatory,TrustServerCertificate=true,ConnectTimeout=5,Pooling=false,ApplicationName="DBMonitor.DBTest/"+settings.RunId}.ConnectionString);
        try{await c.OpenAsync(token);return c;}catch{await c.DisposeAsync();throw;}
    }
    static async Task<int> Exec(SqlConnection c,string sql,CancellationToken token,int timeout=60,params (string,object)[] values)
    {
        using var cmd=c.CreateCommand();cmd.CommandText=sql;cmd.CommandTimeout=timeout;
        foreach(var (key,value) in values)cmd.Parameters.AddWithValue(key,value);
        return await cmd.ExecuteNonQueryAsync(token);
    }
    static async Task<List<Dictionary<string,object?>>> Rows(SqlConnection c,string sql,CancellationToken token,int timeout=30)
    {
        using var cmd=c.CreateCommand();cmd.CommandText=sql;cmd.CommandTimeout=timeout;
        await using var reader=await cmd.ExecuteReaderAsync(token);List<Dictionary<string,object?>> rows=[];
        do{while(await reader.ReadAsync(token)){var row=new Dictionary<string,object?>();for(int i=0;i<reader.FieldCount;i++)row[reader.GetName(i)]=reader.IsDBNull(i)?null:reader.GetValue(i);rows.Add(row);}}while(await reader.NextResultAsync(token));return rows;
    }
    async Task Guard(SqlConnection c,CancellationToken token)
    {
        if(File.Exists(Path.Combine(settings.OutputDirectory,"STOP")))throw new InvalidOperationException("Operator STOP file detected.");
        var rows=await Rows(c,"""
            SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ServerName')) server_name,d.state_desc,d.recovery_model_desc,d.is_read_only,d.group_database_id FROM sys.databases d WHERE database_id=DB_ID();
            SELECT MIN(v.available_bytes) free_bytes FROM sys.master_files f CROSS APPLY sys.dm_os_volume_stats(f.database_id,f.file_id) v WHERE f.database_id IN(1,DB_ID());
            SELECT available_physical_memory_kb available_kb FROM sys.dm_os_sys_memory;
            SELECT used_log_space_in_bytes used_log FROM sys.dm_db_log_space_usage;
            """,token);
        if(!string.Equals((string?)rows[0]["server_name"],"EXAMPLE-SQL-01",StringComparison.OrdinalIgnoreCase)||(string?)rows[0]["state_desc"]!="ONLINE"||(string?)rows[0]["recovery_model_desc"]!="FULL"||Convert.ToBoolean(rows[0]["is_read_only"]))throw new InvalidOperationException("DBTEST target/state changed.");
        if(Convert.ToInt64(rows[1]["free_bytes"])<8L*1024*1024*1024||Convert.ToInt64(rows[2]["available_kb"])<512L*1024||Convert.ToInt64(rows[3]["used_log"])>4L*1024*1024*1024)throw new InvalidOperationException("Disk, memory or log reserve reached.");
        if(rows[0]["group_database_id"] is not null)
        {
            var ag=await Rows(c,"SELECT sys.fn_hadr_is_primary_replica(N'DBTEST') is_primary; SELECT is_local,synchronization_health_desc,is_suspended,log_send_queue_size,redo_queue_size FROM sys.dm_hadr_database_replica_states WHERE database_id=DB_ID();",token);
            if(Convert.ToInt32(ag[0]["is_primary"])!=1||ag.Count<3||ag.Skip(1).Any(r=>(string?)r["synchronization_health_desc"]!="HEALTHY"||Convert.ToBoolean(r["is_suspended"])||Convert.ToInt64(r["log_send_queue_size"]??0)>512*1024||Convert.ToInt64(r["redo_queue_size"]??0)>1024*1024))throw new InvalidOperationException("AG role, health or replication queue guard reached.");
            if(DateTimeOffset.UtcNow-lastSecondaryCheck>TimeSpan.FromSeconds(15))
            {
                await using var secondary=await Open(token,true);
                var volumes=await Rows(secondary,"SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ServerName')) server_name; SELECT f.name,f.physical_name,v.available_bytes free_bytes FROM sys.master_files f CROSS APPLY sys.dm_os_volume_stats(f.database_id,f.file_id) v WHERE f.database_id=DB_ID(N'DBTEST');",token);
                if(!string.Equals((string?)volumes[0]["server_name"],"EXAMPLE-SQL-02",StringComparison.OrdinalIgnoreCase)||volumes.Count<3||volumes.Skip(1).Any(r=>Convert.ToInt64(r["free_bytes"])<8L*1024*1024*1024))throw new InvalidOperationException("Secondary target or disk reserve guard reached.");
                Event("ag_capacity",new{replicas=ag,secondary=volumes});lastSecondaryCheck=DateTimeOffset.UtcNow;
            }
        }
    }
    async Task Backup(SqlConnection c,CancellationToken token)
    {
        var file=Path.Combine(backupDirectory,$"DBMonitor_DBTEST_{settings.RunId}_{++backups:D4}.trn");
        if(File.Exists(file))throw new InvalidOperationException("Backup file already exists.");
        await Exec(c,"BACKUP LOG [DBTEST] TO DISK=@path WITH COMPRESSION,CHECKSUM;",token,180,("@path",file));
        Event("log_backup",new{file});
    }
    async Task Prepare()
    {
        await using var c=await Open(Stop);await Guard(c,Stop);
        var rows=await Rows(c,"SELECT CONVERT(nvarchar(256),SERVERPROPERTY('InstanceDefaultBackupPath')) backup_path; SELECT COUNT_BIG(*) full_backups FROM msdb.dbo.backupset WHERE database_name=N'DBTEST' AND type='D' AND is_copy_only=0 AND backup_finish_date IS NOT NULL;",Stop);
        backupDirectory=(string)rows[0]["backup_path"]!;
        if(!backupDirectory.StartsWith("C:\\",StringComparison.OrdinalIgnoreCase)||Convert.ToInt64(rows[1]["full_backups"])<1)throw new InvalidOperationException("Expected full backup and C: backup path required.");
        Event("preflight",await Rows(c,"SELECT name,size*8.0/1024 size_mib,physical_name FROM sys.database_files; SELECT counter_name,instance_name,cntr_value FROM sys.dm_os_performance_counters WHERE counter_name='Number of Deadlocks/sec' AND instance_name='_Total';",Stop));
        if(settings.Resume)
        {
            var owned=await Rows(c,$"SELECT t.name,CONVERT(nvarchar(128),e.value) run_id FROM sys.tables t JOIN sys.extended_properties e ON e.major_id=t.object_id AND e.minor_id=0 AND e.class=1 AND e.name=N'DBMonitor.TestRun' WHERE t.object_id IN(OBJECT_ID(N'{Table}'),OBJECT_ID(N'{Probe}'));",Stop);
            if(owned.Count!=2||owned.Any(r=>(string?)r["run_id"]!=settings.RunId))throw new InvalidOperationException("Resume requires both original run ownership markers.");
            var count=await Rows(c,$"SELECT COALESCE(MAX(Id),0) last_id FROM {Table}; SELECT SUM(row_count) row_count FROM sys.dm_db_partition_stats WHERE object_id=OBJECT_ID(N'{Table}') AND index_id=1;",Stop);
            inserted=Convert.ToInt64(count[0]["last_id"]);
            if(inserted!=Convert.ToInt64(count[1]["row_count"])||inserted<0||inserted>TotalRows)throw new InvalidOperationException("Existing rows are not the expected contiguous workload data.");
            var previousFiles=Directory.GetFiles(backupDirectory,$"DBMonitor_DBTEST_{settings.RunId}_*.trn");
            backups=previousFiles.Select(f=>int.Parse(Path.GetFileNameWithoutExtension(f).Split('_')[^1])).DefaultIfEmpty(0).Max();
            Event("resume_existing_tables",new{Table,Probe,insertedRows=inserted,previousBackups=backups});await Backup(c,Stop);return;
        }
        // No DROP, overwrite, recovery-mode change, global tuning, or cache flush.
        await Exec(c,$"""
            SET XACT_ABORT ON;
            IF OBJECT_ID(N'{Table}') IS NOT NULL OR OBJECT_ID(N'{Probe}') IS NOT NULL THROW 51000,'Test objects already exist',1;
            BEGIN TRANSACTION;
            CREATE TABLE {Table}(Id bigint NOT NULL PRIMARY KEY CLUSTERED,Revision int NOT NULL,Payload varbinary(7900) NOT NULL) WITH(DATA_COMPRESSION=NONE);
            CREATE TABLE {Probe}(Id int NOT NULL PRIMARY KEY,Revision int NOT NULL);
            INSERT {Probe} VALUES(1,0),(2,0);
            EXEC sys.sp_addextendedproperty @name=N'DBMonitor.TestRun',@value=N'{settings.RunId}',@level0type=N'SCHEMA',@level0name=N'dbo',@level1type=N'TABLE',@level1name=N'DBMonitor_Payload_{settings.RunId}';
            EXEC sys.sp_addextendedproperty @name=N'DBMonitor.TestRun',@value=N'{settings.RunId}',@level0type=N'SCHEMA',@level0name=N'dbo',@level1type=N'TABLE',@level1name=N'DBMonitor_Deadlock_{settings.RunId}';
            COMMIT;
            """,Stop);
        Event("tables_created",new{Table,Probe,TargetBytes,TotalRows,backupDirectory});
        await Backup(c,Stop);
    }
    async Task Fill()
    {
        phase="insert_20gib";Event("stage_start");await using var c=await Open(Stop);long sinceBackup=0;var progress=Stopwatch.StartNew();
        while(inserted<TotalRows)
        {
            var paused=false;
            while(true)
            {
                var queue=await Rows(c,"SELECT COALESCE(MAX(COALESCE(redo_queue_size,0)),0) redo_kib,COALESCE(MAX(COALESCE(log_send_queue_size,0)),0) send_kib FROM sys.dm_hadr_database_replica_states WHERE database_id=DB_ID() AND is_local=0;",Stop);
                var limit=paused?128*1024:256*1024;
                if(Convert.ToInt64(queue[0]["redo_kib"])<=limit&&Convert.ToInt64(queue[0]["send_kib"])<=limit)break;
                if(!paused){Event("replication_throttle",queue);paused=true;}
                await Guard(c,Stop);await Task.Delay(5000,Stop);
            }
            if(paused)Event("replication_caught_up");
            await Guard(c,Stop);var take=(int)Math.Min(8000,TotalRows-inserted);
            var count=await Exec(c,$"""
                SET XACT_ABORT ON; SET LOCK_TIMEOUT 5000;
                WITH d(n) AS(SELECT n FROM(VALUES(0),(1),(2),(3),(4),(5),(6),(7),(8),(9))a(n)),
                nums AS(SELECT TOP(@take) 1+a.n+10*b.n+100*c.n+1000*d.n n FROM d a CROSS JOIN d b CROSS JOIN d c CROSS JOIN d ORDER BY n)
                INSERT {Table}(Id,Revision,Payload)
                SELECT @offset+n,0,SUBSTRING(CONVERT(varbinary(max),REPLICATE(CONVERT(varchar(max),CONVERT(varchar(64),HASHBYTES('SHA2_256',CONVERT(varchar(30),@offset+n)),2)),124)),1,CASE WHEN @offset+n=@total THEN @last ELSE 7900 END)
                FROM nums OPTION(MAXDOP 1);
                """,Stop,120,("@take",take),("@offset",inserted),("@total",TotalRows),("@last",TargetBytes-(TotalRows-1)*PayloadLength));
            if(count!=take)throw new InvalidOperationException("Unexpected inserted row count.");
            Interlocked.Add(ref inserted,count);sinceBackup+=count*PayloadLength;
            if(sinceBackup>=512L*1024*1024){await Backup(c,Stop);sinceBackup=0;}
            if(progress.Elapsed.TotalSeconds>=15){Event("progress",Counts());progress.Restart();}
            await Task.Delay(50,Stop);
        }
        await Exec(c,"CHECKPOINT;",Stop,180);await Backup(c,Stop);Event("stage_end",Counts());
    }
    async Task Observe(CancellationToken token)
    {
        try{await using var c=await Open(token);while(!token.IsCancellationRequested){await Guard(c,token);Event("progress",Counts());await Task.Delay(15000,token);}}
        catch(OperationCanceledException)when(token.IsCancellationRequested){}
        catch(Exception e){Event("guard_stop",e.Message);await deadline.CancelAsync();}
    }
    async Task Scan(CancellationToken token)
    {
        await using var c=await Open(token);
        while(!token.IsCancellationRequested)
        {
            try{await Rows(c,$"SELECT COUNT_BIG(*) n,CHECKSUM_AGG(BINARY_CHECKSUM(Payload)) checksum_value FROM {Table} WITH(READUNCOMMITTED) OPTION(MAXDOP 1);",token,240);Interlocked.Increment(ref scans);}
            catch(SqlException e)when(e.Number==-2){Interlocked.Increment(ref queryTimeouts);Event("query_timeout",new{number=e.Number,meaning="Client command timeout; not disk I/O timeout"});}
            await Task.Delay(100,token);
        }
    }
    async Task Update(CancellationToken token)
    {
        await using var c=await Open(token);var timer=Stopwatch.StartNew();
        while(!token.IsCancellationRequested)
        {
            var id=Random.Shared.NextInt64(1,TotalRows-1000);
            await Exec(c,$"SET XACT_ABORT ON;SET LOCK_TIMEOUT 10000; UPDATE {Table} SET Revision=Revision+1 WHERE Id BETWEEN @id AND @id+255 OPTION(MAXDOP 1);",token,60,("@id",id));
            Interlocked.Increment(ref updates);
            if(timer.Elapsed.TotalSeconds>=60){await Exec(c,"CHECKPOINT;",token,180);await Backup(c,token);timer.Restart();}
            await Task.Delay(200,token);
        }
    }
    async Task Deadlock(CancellationToken token)
    {
        await using var a=await Open(token);await using var b=await Open(token);
        while(!token.IsCancellationRequested)
        {
            await using var ta=(SqlTransaction)await a.BeginTransactionAsync(token);await using var tb=(SqlTransaction)await b.BeginTransactionAsync(token);
            async Task Step(SqlConnection c,SqlTransaction t,int id){using var cmd=c.CreateCommand();cmd.Transaction=t;cmd.CommandTimeout=20;cmd.CommandText=$"SET DEADLOCK_PRIORITY LOW; UPDATE {Probe} WITH(ROWLOCK) SET Revision=Revision+1 WHERE Id={id};";await cmd.ExecuteNonQueryAsync(token);}
            try
            {
                await Step(a,ta,1);await Step(b,tb,2);
                async Task Cross(SqlConnection c,SqlTransaction t,int id)
                {
                    try{await Step(c,t,id);await t.RollbackAsync(CancellationToken.None);}
                    catch(SqlException e)when(e.Number==1205){Interlocked.Increment(ref deadlocks);Event("deadlock_victim",new{number=1205,session=c.ServerProcessId});}
                }
                await Task.WhenAll(Cross(a,ta,2),Cross(b,tb,1));
            }
            finally{try{await ta.RollbackAsync(CancellationToken.None);}catch(InvalidOperationException){}try{await tb.RollbackAsync(CancellationToken.None);}catch(InvalidOperationException){}}
            await Task.Delay(10000,token);
        }
    }
    async Task Stress()
    {
        phase="io_and_deadlocks";Event("stage_start",new{seconds=480,scanWorkers=2,updateWorkers=1,deadlockSessions=2,maxDop=1});
        using var stage=CancellationTokenSource.CreateLinkedTokenSource(Stop);stage.CancelAfter(TimeSpan.FromMinutes(8));
        async Task Worker(Func<CancellationToken,Task> action)
        {
            try{await action(stage.Token);}catch(OperationCanceledException)when(stage.IsCancellationRequested){}catch(SqlException)when(stage.IsCancellationRequested){}
            catch(Exception e){Event("worker_error",new{type=e.GetType().Name,e.Message});await deadline.CancelAsync();}
        }
        await Task.WhenAll(Worker(Scan),Worker(Scan),Worker(Update),Worker(Deadlock));Stop.ThrowIfCancellationRequested();Event("stage_end",Counts());
        await using var c=await Open(Stop);await Exec(c,"CHECKPOINT;",Stop,180);await Backup(c,Stop);
    }
    public async Task<int> Run()
    {
        bool success=false;string? error=null;Task? observer=null;using var observerStop=CancellationTokenSource.CreateLinkedTokenSource(Stop);
        try
        {
            Event("run_start",new{settings.RunId,TargetBytes,TotalRows,maxMinutes=90});await Prepare();observer=Observe(observerStop.Token);await Fill();await Stress();
            phase="verify";await using var c=await Open(Stop);
            var result=await Rows(c,$"SELECT COUNT_BIG(*) rows,SUM(CONVERT(bigint,DATALENGTH(Payload))) payload_bytes,MIN(Id) min_id,MAX(Id) max_id FROM {Table} OPTION(MAXDOP 1); SELECT Id,Revision FROM {Probe}; SELECT name,size*8.0/1024 size_mib,FILEPROPERTY(name,'SpaceUsed')*8.0/1024 used_mib FROM sys.database_files; SELECT cntr_value deadlock_total FROM sys.dm_os_performance_counters WHERE counter_name='Number of Deadlocks/sec' AND instance_name='_Total';",Stop,600);
            Event("verification",result);if(Convert.ToInt64(result[0]["payload_bytes"])!=TargetBytes||Convert.ToInt64(result[0]["rows"])!=TotalRows)throw new InvalidOperationException("Payload verification failed.");
            if(deadlocks==0)throw new InvalidOperationException("No genuine error 1205 observed.");
            phase="cooldown";Event("stage_start",new{seconds=150});await Task.Delay(150000,Stop);success=true;
        }
        catch(Exception e){error=e.Message;Event("run_error",new{type=e.GetType().Name,e.Message});}
        finally
        {
            await observerStop.CancelAsync();if(observer is not null)await observer;
            phase="finished";var result=new{completedAt=DateTimeOffset.UtcNow,success,error,Table,Probe,counts=Counts()};
            File.WriteAllText(Path.Combine(settings.OutputDirectory,"result.json"),JsonSerializer.Serialize(result,new JsonSerializerOptions{WriteIndented=true}));Event("run_end",result);
        }
        return success?0:1;
    }
}
