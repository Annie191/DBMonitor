using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

if(args.Length!=2||args[0] is not ("--inspect" or "--run"))return 2;
var config=JsonSerializer.Deserialize<Config>(File.ReadAllText(args[1]))!;
if(config.Endpoint!="tcp:192.0.2.21,1433"||config.ExpectedServer!="EXAMPLE-SQL-01"||!Regex.IsMatch(config.RunId,"^[0-9]{8}_[0-9]{6}$")||!Path.IsPathFullyQualified(config.OutputDirectory))throw new ArgumentException("Explicit lab endpoint and run directory required");
Directory.CreateDirectory(config.OutputDirectory);
return await new Lab(config).Run(args[0]=="--inspect");

sealed record Config(string Endpoint,string ExpectedServer,string RunId,string OutputDirectory);
sealed class Lab(Config cfg)
{
    readonly CancellationTokenSource stop=new(TimeSpan.FromMinutes(12));
    readonly object gate=new();
    long inserted,scans,updates,hashes,deadlocks,commandTimeouts,lockTimeouts;
    string phase="preflight";
    string Prefix=>"DBMonitor.LayeredLoad/"+cfg.RunId+"/";
    string Probe=>"dbo.DBMonitor_LayeredProbe_"+cfg.RunId;
    string Payload=>"dbo.DBMonitor_LayeredData_"+cfg.RunId;
    CancellationToken Token=>stop.Token;
    void Event(string kind,object? data=null){lock(gate)File.AppendAllText(Path.Combine(cfg.OutputDirectory,"events.jsonl"),JsonSerializer.Serialize(new{time=DateTimeOffset.UtcNow,phase,kind,data})+Environment.NewLine);}
    object Counts()=>new{insertedRows=inserted,insertedPayloadBytes=inserted*7900,scans,updateBatches=updates,hashQueries=hashes,deadlocks,commandTimeouts,lockTimeouts};
    async Task<SqlConnection> Open(string role,CancellationToken token)
    {
        var c=new SqlConnection(new SqlConnectionStringBuilder{DataSource=cfg.Endpoint,InitialCatalog="DBTEST",IntegratedSecurity=true,Encrypt=SqlConnectionEncryptOption.Mandatory,TrustServerCertificate=true,ConnectTimeout=15,Pooling=false,ApplicationName=Prefix+role}.ConnectionString);
        try{await c.OpenAsync(token);return c;}catch{await c.DisposeAsync();throw;}
    }
    static async Task<List<Dictionary<string,object?>>> Rows(SqlConnection c,string sql,CancellationToken token,int timeout=20)
    {
        using var cmd=c.CreateCommand();cmd.CommandText=sql;cmd.CommandTimeout=timeout;
        await using var r=await cmd.ExecuteReaderAsync(token);List<Dictionary<string,object?>> rows=[];int set=0;
        do{while(await r.ReadAsync(token)){var row=new Dictionary<string,object?>{{"set",set}};for(int i=0;i<r.FieldCount;i++)row[r.GetName(i)]=r.IsDBNull(i)?null:r.GetValue(i);rows.Add(row);}set++;}while(await r.NextResultAsync(token));return rows;
    }
    static async Task<int> Exec(SqlConnection c,string sql,CancellationToken token,int timeout=45,SqlTransaction? transaction=null)
    {
        using var cmd=c.CreateCommand();cmd.CommandText=sql;cmd.CommandTimeout=timeout;cmd.Transaction=transaction;return await cmd.ExecuteNonQueryAsync(token);
    }
    async Task<object> Guard(SqlConnection c,CancellationToken token,bool requireSecondary=true)
    {
        if(File.Exists(Path.Combine(cfg.OutputDirectory,"STOP")))throw new InvalidOperationException("Operator STOP");
        var rows=await Rows(c,"""
          SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ServerName')) server_name,DB_NAME() database_name,state_desc,is_read_only,recovery_model_desc,sys.fn_hadr_is_primary_replica(DB_NAME()) is_primary FROM sys.databases WHERE database_id=DB_ID();
          SELECT MIN(v.available_bytes) free_bytes FROM sys.master_files f CROSS APPLY sys.dm_os_volume_stats(f.database_id,f.file_id)v WHERE f.database_id IN(1,2,DB_ID());
          SELECT available_physical_memory_kb memory_kib FROM sys.dm_os_sys_memory;
          SELECT used_log_space_in_bytes used_log FROM sys.dm_db_log_space_usage;
          SELECT ar.replica_server_name,drs.is_local,drs.synchronization_health_desc,drs.is_suspended,drs.log_send_queue_size,drs.redo_queue_size FROM sys.dm_hadr_database_replica_states drs JOIN sys.availability_replicas ar ON ar.replica_id=drs.replica_id WHERE drs.group_database_id=(SELECT group_database_id FROM sys.dm_hadr_database_replica_states WHERE is_local=1 AND database_id=DB_ID());
          """,token);
        var identity=rows.Single(r=>Convert.ToInt32(r["set"])==0);
        if(!string.Equals(identity["server_name"]?.ToString(),cfg.ExpectedServer,StringComparison.OrdinalIgnoreCase)||identity["database_name"]?.ToString()!="DBTEST"||identity["state_desc"]?.ToString()!="ONLINE"||Convert.ToBoolean(identity["is_read_only"])||!Convert.ToBoolean(identity["is_primary"]))throw new InvalidOperationException("Target identity or primary state changed");
        long Value(int set,string name)=>Convert.ToInt64(rows.Single(r=>Convert.ToInt32(r["set"])==set)[name]);
        if(Value(1,"free_bytes")<8L*1024*1024*1024||Value(2,"memory_kib")<512*1024||Value(3,"used_log")>2L*1024*1024*1024)throw new InvalidOperationException("Disk/memory/transaction-log reserve reached");
        var ag=rows.Where(r=>Convert.ToInt32(r["set"])==4).ToList();
        if(ag.Count<2||ag.Any(r=>r["synchronization_health_desc"]?.ToString()!="HEALTHY"||Convert.ToBoolean(r["is_suspended"])||Convert.ToInt64(r["log_send_queue_size"]??0)>512*1024||Convert.ToInt64(r["redo_queue_size"]??0)>512*1024))throw new InvalidOperationException("AG health/queue guard reached");
        object? secondary=null;
        if(requireSecondary){
            var sample=JsonSerializer.Deserialize<Storage>(File.ReadAllText(Path.Combine(cfg.OutputDirectory,"secondary.json")))!;
            var age=(DateTimeOffset.UtcNow-sample.ObservedAt).TotalSeconds;
            if(sample.ServerName!="EXAMPLE-SQL-02"||age is < -30 or >180||sample.Volumes.Count==0||sample.Volumes.Any(v=>v.FreeBytes<8L*1024*1024*1024))throw new InvalidOperationException("Secondary storage stale or reserve reached");
            secondary=sample;
        }
        return new{primary=rows,secondary};
    }
    async Task Prepare(SqlConnection c)
    {
        var existing=await Rows(c,$"SELECT COUNT(*) n FROM sys.dm_exec_sessions WHERE program_name LIKE 'DBMonitor.LayeredLoad/%' AND session_id<>@@SPID;",Token);
        if(Convert.ToInt32(existing[0]["n"])!=0)throw new InvalidOperationException("Another test workload is active");
        await Exec(c,$"""
          SET XACT_ABORT ON;
          IF OBJECT_ID(N'{Probe}') IS NOT NULL OR OBJECT_ID(N'{Payload}') IS NOT NULL THROW 51000,'Unique test objects already exist',1;
          BEGIN TRAN;
          CREATE TABLE {Probe}(Id int NOT NULL PRIMARY KEY,Revision int NOT NULL);
          INSERT {Probe} VALUES(1,0),(2,0),(3,0);
          CREATE TABLE {Payload}(Id int NOT NULL PRIMARY KEY,Revision int NOT NULL DEFAULT 0,Payload varbinary(7900) NOT NULL);
          EXEC sys.sp_addextendedproperty @name=N'DBMonitor.TestRun',@value=N'{cfg.RunId}',@level0type=N'SCHEMA',@level0name=N'dbo',@level1type=N'TABLE',@level1name=N'DBMonitor_LayeredProbe_{cfg.RunId}';
          EXEC sys.sp_addextendedproperty @name=N'DBMonitor.TestRun',@value=N'{cfg.RunId}',@level0type=N'SCHEMA',@level0name=N'dbo',@level1type=N'TABLE',@level1name=N'DBMonitor_LayeredData_{cfg.RunId}';
          COMMIT;
          """,Token);
        Event("created_test_objects",new{Probe,Payload});
    }
    async Task Rollback(SqlTransaction tx){try{if(tx.Connection is not null)await tx.RollbackAsync(CancellationToken.None);}catch(InvalidOperationException){}}
    async Task Blocking()
    {
        phase="blocked_writes_and_timeouts";Event("stage_start",new{holderSeconds=90,commandTimeoutSeconds=30,lockTimeoutSeconds=8});
        await using var holder=await Open("blocking-holder",Token);await using var tx=(SqlTransaction)await holder.BeginTransactionAsync(Token);
        await Exec(holder,$"UPDATE {Probe} WITH(ROWLOCK) SET Revision=Revision+1 WHERE Id=3",Token,30,tx);
        Event("blocker_holding",new{session=holder.ServerProcessId});
        async Task Writer(string role,int timeout,int lockMs,bool expectedTimeout){
            await using var c=await Open(role,Token);await using var t=(SqlTransaction)await c.BeginTransactionAsync(Token);var clock=Stopwatch.StartNew();
            try{await Exec(c,$"SET LOCK_TIMEOUT {lockMs};UPDATE {Probe} WITH(ROWLOCK) SET Revision=Revision+1 WHERE Id=3;",Token,timeout,t);if(expectedTimeout)throw new InvalidOperationException("Expected write timeout was not observed");Event("blocked_write_completed",new{role,elapsedSeconds=clock.Elapsed.TotalSeconds});}
            catch(SqlException e)when(expectedTimeout&&e.Number is -2 or 1222){if(e.Number==-2)Interlocked.Increment(ref commandTimeouts);else Interlocked.Increment(ref lockTimeouts);Event("write_timeout",new{role,errorNumber=e.Number,elapsedSeconds=clock.Elapsed.TotalSeconds});}
            finally{await Rollback(t);}
        }
        var writers=new[]{Writer("application-write-timeout",30,-1,true),Writer("lock-timeout",25,8000,true),Writer("long-blocked-write",120,-1,false)};
        try{await Task.WhenAll(Task.WhenAll(writers.Take(2)),Task.Delay(TimeSpan.FromSeconds(90),Token));}
        finally{await Rollback(tx);try{await Task.WhenAll(writers);}catch when(Token.IsCancellationRequested){}}
        Event("stage_end",Counts());
    }
    async Task Fill(CancellationToken token)
    {
        await using var c=await Open("bounded-insert",token);
        while(inserted<32768&&!token.IsCancellationRequested){
            await Throttle(c,token);
            var first=inserted+1;var take=Math.Min(1024,32768-inserted);
            var count=await Exec(c,$"""
              SET XACT_ABORT ON;
              WITH d(n) AS(SELECT n FROM(VALUES(0),(1),(2),(3),(4),(5),(6),(7),(8),(9))v(n)),
              numbers AS(SELECT TOP({take}) ROW_NUMBER() OVER(ORDER BY(SELECT NULL))+{first}-1 id FROM d a CROSS JOIN d b CROSS JOIN d c CROSS JOIN d e)
              INSERT {Payload}(Id,Payload) SELECT id,CONVERT(varbinary(7900),REPLICATE(CHAR(65+id%26),7900)) FROM numbers OPTION(MAXDOP 1);
              """,token);
            if(count!=take)throw new InvalidOperationException("Unexpected bounded insert count");Interlocked.Add(ref inserted,count);Event("insert_batch",new{inserted});await Task.Delay(250,token);
        }
        await Exec(c,"CHECKPOINT;",token,30);Event("bounded_insert_complete",Counts());
    }
    async Task Throttle(SqlConnection c,CancellationToken token)
    {
        while(!token.IsCancellationRequested){
            var q=await Rows(c,"SELECT COALESCE(MAX(log_send_queue_size),0) sends,COALESCE(MAX(redo_queue_size),0) redo FROM sys.dm_hadr_database_replica_states WHERE group_database_id=(SELECT group_database_id FROM sys.dm_hadr_database_replica_states WHERE is_local=1 AND database_id=DB_ID());",token);
            if(Convert.ToInt64(q[0]["sends"])<128*1024&&Convert.ToInt64(q[0]["redo"])<128*1024)return;
            Event("write_throttled",q);await Task.Delay(2000,token);
        }
        token.ThrowIfCancellationRequested();
    }
    async Task Scan(string role,bool compute,CancellationToken token)
    {
        await using var c=await Open(role,token);
        while(!token.IsCancellationRequested){
            if(inserted<1024){await Task.Delay(500,token);continue;}
            var sql=compute?$"SELECT CHECKSUM_AGG(BINARY_CHECKSUM(HASHBYTES('SHA2_512',Payload))) h FROM {Payload} WITH(READUNCOMMITTED) WHERE Id<=8192 OPTION(MAXDOP 1);":$"SELECT COUNT_BIG(*) n,CHECKSUM_AGG(BINARY_CHECKSUM(Payload)) h FROM {Payload} WITH(READUNCOMMITTED) OPTION(MAXDOP 1);";
            await Rows(c,sql,token,60);if(compute)Interlocked.Increment(ref hashes);else Interlocked.Increment(ref scans);await Task.Delay(200,token);
        }
    }
    async Task Update(CancellationToken token)
    {
        await using var c=await Open("range-update",token);
        while(!token.IsCancellationRequested){
            if(inserted<2048){await Task.Delay(500,token);continue;}
            await Throttle(c,token);var first=Random.Shared.Next(1,(int)inserted-511);
            await Exec(c,$"SET XACT_ABORT ON;SET LOCK_TIMEOUT 5000;UPDATE {Payload} SET Revision=Revision+1 WHERE Id BETWEEN {first} AND {first+511} OPTION(MAXDOP 1);",token,30);Interlocked.Increment(ref updates);await Task.Delay(250,token);
        }
    }
    async Task Deadlock(CancellationToken token)
    {
        await using var a=await Open("deadlock-a",token);await using var b=await Open("deadlock-b",token);
        for(int round=0;round<6&&!token.IsCancellationRequested;round++){
            await using var ta=(SqlTransaction)await a.BeginTransactionAsync(token);await using var tb=(SqlTransaction)await b.BeginTransactionAsync(token);
            async Task Step(SqlConnection c,SqlTransaction t,int id)=>await Exec(c,$"SET DEADLOCK_PRIORITY LOW;UPDATE {Probe} WITH(ROWLOCK) SET Revision=Revision+1 WHERE Id={id};",token,20,t);
            try{
                await Step(a,ta,1);await Step(b,tb,2);
                async Task Cross(SqlConnection c,SqlTransaction t,int id){try{await Step(c,t,id);await Rollback(t);}catch(SqlException e)when(e.Number==1205){Interlocked.Increment(ref deadlocks);Event("deadlock_victim",new{session=c.ServerProcessId,errorNumber=e.Number});}}
                await Task.WhenAll(Cross(a,ta,2),Cross(b,tb,1));
            }finally{await Rollback(ta);await Rollback(tb);}
            await Task.Delay(10000,token);
        }
    }
    async Task Mixed()
    {
        phase="bounded_mixed_load";Event("stage_start",new{seconds=180,maxDop=1,maxInsertedRows=32768,maxPayloadBytes=32768L*7900});
        using var stage=CancellationTokenSource.CreateLinkedTokenSource(Token);stage.CancelAfter(TimeSpan.FromSeconds(180));
        async Task Worker(Func<CancellationToken,Task> work){try{await work(stage.Token);}catch(OperationCanceledException)when(stage.IsCancellationRequested){}catch(SqlException)when(stage.IsCancellationRequested){}catch{await stop.CancelAsync();await stage.CancelAsync();throw;}}
        await Task.WhenAll(Worker(Fill),Worker(t=>Scan("scan-1",false,t)),Worker(t=>Scan("scan-2",false,t)),Worker(t=>Scan("compute",true,t)),Worker(Update),Worker(Deadlock));
        Token.ThrowIfCancellationRequested();Event("stage_end",Counts());
    }
    async Task Observe(CancellationToken token)
    {
        try{await using var c=await Open("guard",token);while(!token.IsCancellationRequested){Event("guard",await Guard(c,token));Event("progress",Counts());await Task.Delay(10000,token);}}
        catch(OperationCanceledException)when(token.IsCancellationRequested){}
        catch(Exception e){Event("guard_stop",new{type=e.GetType().Name,error=e is SqlException sql?sql.Number:(int?)null,message=e is SqlException?"SQL guard query failed":e.Message});await stop.CancelAsync();}
    }
    public async Task<int> Run(bool inspect)
    {
        object? final=null;Exception? failure=null;Task? observer=null;
        try{
            await using var c=await Open("preflight",Token);
            var client=await Rows(c,"SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ServerName')) server_name,HOST_NAME() client_host,ORIGINAL_LOGIN() login_name,auth_scheme,encrypt_option,net_transport,client_net_address FROM sys.dm_exec_connections WHERE session_id=@@SPID;",Token);
            Event("client_connection",client);var guard=await Guard(c,Token,!inspect);Event("guard",guard);
            if(inspect){File.WriteAllText(Path.Combine(cfg.OutputDirectory,"inventory.json"),JsonSerializer.Serialize(new{client,guard},new JsonSerializerOptions{WriteIndented=true}));return 0;}
            using var fileLock=new FileStream(Path.Combine(cfg.OutputDirectory,"run.lock"),FileMode.CreateNew,FileAccess.Write,FileShare.Read);
            await Prepare(c);observer=Observe(Token);await Blocking();await Mixed();
            phase="cooldown";Event("stage_start",new{seconds=90});await Task.Delay(90000,Token);
            Event("final_guard",await Guard(c,Token));
            var verified=await Rows(c,$"SELECT COUNT_BIG(*) rows,SUM(CONVERT(bigint,DATALENGTH(Payload))) payload_bytes FROM {Payload};SELECT Id,Revision FROM {Probe} ORDER BY Id;SELECT COUNT(*) remaining_load_sessions FROM sys.dm_exec_sessions WHERE program_name LIKE '{Prefix}%' AND session_id<>@@SPID AND program_name<>'{Prefix}guard';",Token);
            final=verified;
            if(commandTimeouts!=1||lockTimeouts!=1||deadlocks!=6||inserted!=32768)throw new InvalidOperationException("Expected workload results incomplete");
            if(Convert.ToInt64(verified[0]["rows"])!=32768||Convert.ToInt64(verified[0]["payload_bytes"])!=32768L*7900||verified.Where(r=>Convert.ToInt32(r["set"])==1).Count()!=3||verified.Where(r=>Convert.ToInt32(r["set"])==1).Any(r=>Convert.ToInt32(r["Revision"])!=0)||Convert.ToInt32(verified.Single(r=>Convert.ToInt32(r["set"])==2)["remaining_load_sessions"])!=0)throw new InvalidOperationException("Stored rows, rollback, or workload session verification failed");
            Event("completed",new{counts=Counts(),tables=final});
        }catch(Exception e){failure=e;Event("failed",new{type=e.GetType().Name,errorNumber=e is SqlException sql?sql.Number:(int?)null,message=e is SqlException?"SQL command failed":e.Message});}
        finally{await stop.CancelAsync();if(observer is not null)await observer;}
        File.WriteAllText(Path.Combine(cfg.OutputDirectory,inspect?"inventory-error.json":"result.json"),JsonSerializer.Serialize(new{success=failure is null,finishedAt=DateTimeOffset.UtcNow,endpoint=cfg.Endpoint,Probe,Payload,counts=Counts(),tables=final,errorType=failure?.GetType().Name},new JsonSerializerOptions{WriteIndented=true}));
        return failure is null?0:1;
    }
    sealed record Volume(string Name,long FreeBytes);
    sealed record Storage(string ServerName,DateTimeOffset ObservedAt,List<Volume> Volumes);
}
