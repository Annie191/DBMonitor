using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

if(args.Length!=2||args[0] is not ("--inspect" or "--run" or "--verify"))return 2;
var cfg=JsonSerializer.Deserialize<Config>(File.ReadAllText(args[1]))!;
if(cfg.Endpoint!="tcp:192.0.2.21,1433"||cfg.ExpectedServer!="EXAMPLE-SQL-01"||!Regex.IsMatch(cfg.RunId,"^[0-9]{8}_[0-9]{6}$")||cfg.MaxPayloadGiB is <1 or >16||cfg.BatchRows is <1024 or >8192||cfg.BatchRows%1024!=0||cfg.WriteSeconds is <30 or >480||cfg.RampSeconds is <0 or >90||!Path.IsPathFullyQualified(cfg.OutputDirectory))throw new ArgumentException("Explicit lab endpoint and bounded configuration required");
Directory.CreateDirectory(cfg.OutputDirectory);
return await new IoLab(cfg).Run(args[0]);

sealed record Config(string Endpoint,string ExpectedServer,string RunId,string OutputDirectory,int MaxPayloadGiB,int BatchRows=1024,int WriteSeconds=480,int RampSeconds=90);
sealed record Disk(string Name,long FreeBytes);
sealed record Storage(string ServerName,DateTimeOffset ObservedAt,List<Disk> Volumes);

sealed class IoLab(Config cfg)
{
    readonly CancellationTokenSource lifetime=new(TimeSpan.FromMinutes(13));
    readonly CancellationTokenSource loadStop=new();
    readonly object gate=new();
    long inserted,completedBatches,reservedBatches,commandTimeouts,checkpoints;
    volatile bool pauseWrites;
    string phase="preflight";
    string? stopReason;
    string Prefix=>"DBMonitor.IoLoad/"+cfg.RunId+"/";
    long MaxBatches=>cfg.MaxPayloadGiB*1024L*1024*1024/(cfg.BatchRows*7900);
    string Table(int worker)=>"dbo.DBMonitor_IoWrite_"+cfg.RunId+"_"+worker.ToString("00");
    void Event(string kind,object? data=null){lock(gate)File.AppendAllText(Path.Combine(cfg.OutputDirectory,"io-events.jsonl"),JsonSerializer.Serialize(new{time=DateTimeOffset.UtcNow,phase,kind,data})+Environment.NewLine);}
    object Counts()=>new{insertedRows=Interlocked.Read(ref inserted),payloadBytes=Interlocked.Read(ref inserted)*7900,completedBatches=Interlocked.Read(ref completedBatches),commandTimeouts=Interlocked.Read(ref commandTimeouts),checkpoints=Interlocked.Read(ref checkpoints)};
    void StopLoad(string reason){lock(gate){stopReason??=reason;}loadStop.Cancel();Event("load_stop",new{reason});}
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
    static async Task<int> Exec(SqlConnection c,string sql,CancellationToken token,int timeout=30)
    {using var cmd=c.CreateCommand();cmd.CommandText=sql;cmd.CommandTimeout=timeout;return await cmd.ExecuteNonQueryAsync(token);}
    async Task<object> Guard(SqlConnection c,CancellationToken token,bool secondary=true)
    {
        if(File.Exists(Path.Combine(cfg.OutputDirectory,"STOP")))throw new InvalidOperationException("Operator STOP");
        var rows=await Rows(c,"""
          SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ServerName')) server_name,DB_NAME() database_name,state_desc,is_read_only,recovery_model_desc,log_reuse_wait_desc,sys.fn_hadr_is_primary_replica(DB_NAME()) is_primary FROM sys.databases WHERE database_id=DB_ID();
          SELECT MIN(v.available_bytes) free_bytes FROM sys.master_files f CROSS APPLY sys.dm_os_volume_stats(f.database_id,f.file_id)v WHERE f.database_id IN(1,2,DB_ID());
          SELECT available_physical_memory_kb memory_kib FROM sys.dm_os_sys_memory;
          SELECT used_log_space_in_bytes used_log,used_log_space_in_percent used_log_percent FROM sys.dm_db_log_space_usage;
          SELECT ar.replica_server_name,drs.is_local,drs.synchronization_health_desc,drs.is_suspended,drs.log_send_queue_size,drs.redo_queue_size FROM sys.dm_hadr_database_replica_states drs JOIN sys.availability_replicas ar ON ar.replica_id=drs.replica_id WHERE drs.group_database_id=(SELECT group_database_id FROM sys.dm_hadr_database_replica_states WHERE is_local=1 AND database_id=DB_ID());
          SELECT name,type_desc,size,max_size,growth,is_percent_growth FROM sys.database_files;
          SELECT cpu_count,physical_memory_kb FROM sys.dm_os_sys_info;
          SELECT database_id,file_id,num_of_reads,num_of_writes,num_of_bytes_read,num_of_bytes_written,io_stall_read_ms,io_stall_write_ms FROM sys.dm_io_virtual_file_stats(DB_ID(),NULL);
          """,token);
        var id=rows.Single(r=>Convert.ToInt32(r["set"])==0);
        if(!string.Equals(id["server_name"]?.ToString(),cfg.ExpectedServer,StringComparison.OrdinalIgnoreCase)||id["database_name"]?.ToString()!="DBTEST"||id["state_desc"]?.ToString()!="ONLINE"||Convert.ToBoolean(id["is_read_only"])||!Convert.ToBoolean(id["is_primary"]))throw new InvalidOperationException("Identity, database availability, or primary role changed");
        long V(int set,string key)=>Convert.ToInt64(rows.Single(r=>Convert.ToInt32(r["set"])==set)[key]);
        if(V(1,"free_bytes")<64L*1024*1024*1024||V(2,"memory_kib")<512*1024||V(3,"used_log")>32L*1024*1024*1024)throw new InvalidOperationException("Disk/memory/transaction-log reserve reached");
        var ag=rows.Where(r=>Convert.ToInt32(r["set"])==4).ToList();
        long Q(Dictionary<string,object?> r,string key)=>Convert.ToInt64(r[key]??0);
        if(ag.Count<2||ag.Any(r=>r["synchronization_health_desc"]?.ToString()!="HEALTHY"||Convert.ToBoolean(r["is_suspended"])||Q(r,"log_send_queue_size")>512*1024||Q(r,"redo_queue_size")>512*1024))throw new InvalidOperationException("AG health or queue guard reached");
        pauseWrites=ag.Any(r=>Q(r,"log_send_queue_size")>=128*1024||Q(r,"redo_queue_size")>=128*1024);
        Storage? disk=null;
        if(secondary){disk=JsonSerializer.Deserialize<Storage>(File.ReadAllText(Path.Combine(cfg.OutputDirectory,"secondary.json")))!;var age=(DateTimeOffset.UtcNow-disk.ObservedAt).TotalSeconds;
            if(disk.ServerName!="EXAMPLE-SQL-02"||age is < -30 or >180||disk.Volumes.Count==0||disk.Volumes.Any(v=>v.FreeBytes<64L*1024*1024*1024))throw new InvalidOperationException("Secondary disk reserve or freshness guard reached");}
        return new{primary=rows,secondary=disk,pauseWrites};
    }
    async Task Prepare(SqlConnection c,CancellationToken token)
    {
        var other=await Rows(c,"SELECT COUNT(*) n FROM sys.dm_exec_sessions WHERE (program_name LIKE 'DBMonitor.IoLoad/%' OR program_name LIKE 'DBMonitor.LayeredLoad/%') AND session_id<>@@SPID;",token);
        if(Convert.ToInt32(other[0]["n"])!=0)throw new InvalidOperationException("Another load test is active");
        for(int i=0;i<8;i++){
            var table=Table(i);var simple=table[4..];
            await Exec(c,$"""
              SET XACT_ABORT ON;
              IF OBJECT_ID(N'{table}') IS NOT NULL THROW 51000,'Unique test table already exists',1;
              BEGIN TRAN;
              CREATE TABLE {table}(Id bigint NOT NULL,Payload binary(7900) NOT NULL,CONSTRAINT PK_{simple} PRIMARY KEY NONCLUSTERED(Id));
              EXEC sys.sp_addextendedproperty @name=N'DBMonitor.TestRun',@value=N'{cfg.RunId}',@level0type=N'SCHEMA',@level0name=N'dbo',@level1type=N'TABLE',@level1name=N'{simple}';
              COMMIT;
              """,token);
        }
        Event("created_test_objects",new{tables=Enumerable.Range(0,8).Select(Table),maxPayloadBytes=MaxBatches*cfg.BatchRows*7900,batchRows=cfg.BatchRows,writeSeconds=cfg.WriteSeconds,commandTimeoutSeconds=30});
    }
    async Task Write(int worker,CancellationToken token)
    {
        try{
            await Task.Delay(worker<2?0:worker<4?cfg.RampSeconds*1000:cfg.RampSeconds*2000,token);
            await using var c=await Open("writer-"+worker,token);
            if(worker is 0 or 2 or 4)phase="write_"+(worker<2?2:worker<4?4:8)+"_workers";
            Event("writer_started",new{worker,session=c.ServerProcessId});
            while(!token.IsCancellationRequested){
                while(pauseWrites)await Task.Delay(1000,token);
                token.ThrowIfCancellationRequested();
                var batch=Interlocked.Increment(ref reservedBatches)-1;if(batch>=MaxBatches)break;
                var first=batch*cfg.BatchRows+1;var clock=Stopwatch.StartNew();
                var count=await Exec(c,$"""
                  SET XACT_ABORT ON;
                  BEGIN TRAN;
                  WITH d(n) AS(SELECT n FROM(VALUES(0),(1),(2),(3),(4),(5),(6),(7),(8),(9))v(n)),
                  numbers AS(SELECT TOP({cfg.BatchRows}) ROW_NUMBER() OVER(ORDER BY(SELECT NULL))+{first}-1 id FROM d a CROSS JOIN d b CROSS JOIN d c CROSS JOIN d e)
                  INSERT {Table(worker)} WITH(TABLOCK)(Id,Payload) SELECT id,CONVERT(binary(7900),REPLICATE(CHAR(65+id%26),7900)) FROM numbers OPTION(MAXDOP 1);
                  COMMIT;
                  """,token);
                if(count!=cfg.BatchRows)throw new InvalidOperationException("Unexpected committed insert count");
                Interlocked.Add(ref inserted,count);Interlocked.Increment(ref completedBatches);
                Event("insert_batch",new{worker,batch,rows=count,seconds=clock.Elapsed.TotalSeconds,totalPayloadBytes=Interlocked.Read(ref inserted)*7900});
            }
            Event("writer_finished",new{worker});
        }catch(OperationCanceledException)when(token.IsCancellationRequested){}
        catch(SqlException)when(token.IsCancellationRequested){}
        catch(SqlException e){if(e.Number==-2)Interlocked.Increment(ref commandTimeouts);Event("writer_error",new{worker,errorNumber=e.Number});StopLoad("Writer SQL error "+e.Number);}
        catch(Exception e){Event("writer_error",new{worker,type=e.GetType().Name,message=e.Message});StopLoad("Writer failed: "+e.GetType().Name);}
    }
    async Task Checkpoint(CancellationToken token)
    {
        try{
            await using var c=await Open("database-checkpoint",token);
            while(!token.IsCancellationRequested){await Task.Delay(15000,token);var clock=Stopwatch.StartNew();await Exec(c,"CHECKPOINT;",token);Interlocked.Increment(ref checkpoints);Event("checkpoint",new{seconds=clock.Elapsed.TotalSeconds});}
        }catch(OperationCanceledException)when(token.IsCancellationRequested){}
        catch(SqlException)when(token.IsCancellationRequested){}
        catch(SqlException e){Event("checkpoint_error",new{errorNumber=e.Number});StopLoad("Checkpoint SQL error "+e.Number);}
        catch(Exception e){Event("checkpoint_error",new{type=e.GetType().Name});StopLoad("Checkpoint failed");}
    }
    async Task Observe(CancellationToken token)
    {
        try{
            await using var c=await Open("guard",token);var nextGuard=DateTimeOffset.MinValue;
            while(!token.IsCancellationRequested){
                if(DateTimeOffset.UtcNow>=nextGuard){Event("guard",await Guard(c,token));Event("progress",Counts());nextGuard=DateTimeOffset.UtcNow.AddSeconds(10);}
                var requests=await Rows(c,$"""
                  SELECT TOP(20) r.session_id,s.program_name,r.command,r.status,r.wait_type,r.wait_time,r.total_elapsed_time,r.blocking_session_id,r.cpu_time,r.logical_reads,r.reads,r.writes
                  FROM sys.dm_exec_requests r JOIN sys.dm_exec_sessions s ON s.session_id=r.session_id WHERE s.program_name LIKE '{Prefix}%' AND r.session_id<>@@SPID ORDER BY r.total_elapsed_time DESC;
                  """,token,15);
                if(requests.Count>0)Event("requests",requests);
                await Task.Delay(2000,token);
            }
        }catch(OperationCanceledException)when(token.IsCancellationRequested){}
        catch(Exception e){Event("guard_failed",new{type=e.GetType().Name,errorNumber=e is SqlException sql?sql.Number:(int?)null,message=e is SqlException?"Guard SQL failed":e.Message});StopLoad("Guard: "+(e is SqlException?"SQL unavailable":e.Message));}
    }
    async Task<object> Verify(SqlConnection c,CancellationToken token)
    {
        List<object> tables=[];long actualRows=0;
        for(int i=0;i<8;i++){
            var r=await Rows(c,$"SELECT COUNT_BIG(*) rows FROM {Table(i)} WITH(INDEX(PK_{Table(i)[4..]}));",token,30);
            var count=Convert.ToInt64(r[0]["rows"]);actualRows+=count;tables.Add(new{name=Table(i),rows=count,payloadBytes=count*7900});
        }
        var state=await Rows(c,$"SELECT COUNT(*) remaining_sessions FROM sys.dm_exec_sessions WHERE program_name LIKE '{Prefix}%' AND session_id<>@@SPID AND program_name<>'{Prefix}guard';SELECT log_reuse_wait_desc FROM sys.databases WHERE database_id=DB_ID();",token);
        return new{actualRows,actualPayloadBytes=actualRows*7900,tables,state};
    }
    public async Task<int> Run(string mode)
    {
        Task? observer=null;Exception? error=null;object? verification=null;object? finalGuard=null;
        using var monitorStop=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        try{
            await using var c=await Open(mode.TrimStart('-'),lifetime.Token);
            var client=await Rows(c,"SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ServerName')) server_name,HOST_NAME() host_name,ORIGINAL_LOGIN() login_name,auth_scheme,encrypt_option,net_transport,client_net_address FROM sys.dm_exec_connections WHERE session_id=@@SPID;",lifetime.Token);Event("connection",client);
            finalGuard=await Guard(c,lifetime.Token,mode!="--inspect");Event("guard",finalGuard);
            if(mode=="--inspect"){File.WriteAllText(Path.Combine(cfg.OutputDirectory,"io-inventory.json"),JsonSerializer.Serialize(new{client,guard=finalGuard},new JsonSerializerOptions{WriteIndented=true}));return 0;}
            if(mode=="--run"){
                using var runLock=new FileStream(Path.Combine(cfg.OutputDirectory,"io-run.lock"),FileMode.CreateNew,FileAccess.Write,FileShare.Read);
                await Prepare(c,lifetime.Token);observer=Observe(monitorStop.Token);
                phase="write_2_workers";Event("stage_start",new{maxWriters=8,maxSeconds=cfg.WriteSeconds,maxPayloadBytes=MaxBatches*cfg.BatchRows*7900,batchRows=cfg.BatchRows});
                using(var stage=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token,loadStop.Token)){
                    stage.CancelAfter(TimeSpan.FromSeconds(cfg.WriteSeconds));var flush=Checkpoint(stage.Token);
                    await Task.WhenAll(Enumerable.Range(0,8).Select(i=>Write(i,stage.Token)));
                    await stage.CancelAsync();await flush;
                }
                Event("write_stage_end",new{counts=Counts(),stopReason});phase="cooldown";
                Event("stage_start",new{seconds=90});await Task.Delay(90000,lifetime.Token);
            }
            phase="verification";verification=await Verify(c,lifetime.Token);finalGuard=await Guard(c,lifetime.Token);Event("final_guard",finalGuard);Event("verification",verification);
        }catch(Exception e){error=e;Event("failed",new{type=e.GetType().Name,errorNumber=e is SqlException sql?sql.Number:(int?)null,message=e is SqlException?"SQL command failed":e.Message});}
        finally{await loadStop.CancelAsync();await monitorStop.CancelAsync();if(observer is not null)await observer;}
        File.WriteAllText(Path.Combine(cfg.OutputDirectory,mode=="--verify"?"io-verification.json":"io-result.json"),JsonSerializer.Serialize(new{success=error is null,finishedAt=DateTimeOffset.UtcNow,endpoint=cfg.Endpoint,counts=Counts(),stopReason,verification,finalGuard,errorType=error?.GetType().Name},new JsonSerializerOptions{WriteIndented=true}));
        return error is null?0:1;
    }
}
