using System.Net.Http.Json;
using System.Text.Json;
using DBMonitor.Contracts;

namespace DBMonitor.Agent;

public sealed class DatabaseLogWorker(AgentOptions options,AgentRunner runner,HttpClient http,DiagnosticLog log,IDatabaseLogReader? reader=null):BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken cancel)
    {
        while(!cancel.IsCancellationRequested)
        {
            try{await RunOnce(cancel);}
            catch(OperationCanceledException) when(cancel.IsCancellationRequested){break;}
            catch(Exception e){log.Emit("database_log_cycle_failed","warning",fields:[("errorType",e.GetType().Name)]);}
            try{await Task.Delay(TimeSpan.FromSeconds(30),cancel);}catch(OperationCanceledException){break;}
        }
    }
    public async Task RunOnce(CancellationToken cancel)
    {
        var targets=runner.DatabaseLogTargets();if(targets.Count==0)return;
        var root=Path.Combine(options.DataDirectory,"database-logs");Directory.CreateDirectory(root);
        using var gate=new FileStream(Path.Combine(root,".lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        var spool=Path.Combine(root,"spool");Directory.CreateDirectory(spool);
        foreach(var file in new DirectoryInfo(spool).GetFiles("*.json").OrderBy(f=>f.Name).Take(10))
        {
            LogRead pending;
            try{pending=JsonSerializer.Deserialize<LogRead>(await File.ReadAllTextAsync(file.FullName,cancel),Wire.Json)??throw new JsonException("Empty queued log batch");}
            catch(JsonException){File.Move(file.FullName,file.FullName+".invalid");Atomic(Path.Combine(root,"gap"),[1]);log.Emit("database_log_spool_invalid","error");continue;}
            var allowed=runner.DatabaseLogTargets();
            if(!allowed.Any(t=>t.Id==pending.Batch.TargetId&&string.Equals($"{t.Host}:{t.Port}",pending.Batch.Endpoint,StringComparison.OrdinalIgnoreCase)))
            {if(allowed.Count>0){file.Delete();log.Emit("database_log_obsolete","warning",pending.Batch.TargetId);}continue;}
            if(pending.Batch.CollectedAt<DateTimeOffset.UtcNow.AddHours(-24))
            {Atomic(Path.Combine(root,"gap"),[1]);file.Delete();log.Emit("database_log_spool_expired","warning",pending.Batch.TargetId);continue;}
            try
            {
            using var budget=CancellationTokenSource.CreateLinkedTokenSource(cancel);budget.CancelAfter(TimeSpan.FromSeconds(5));
            using var response=await http.PostAsJsonAsync(options.ReceiverUrl.TrimEnd('/')+"/api/v1/agent/database-events",pending.Batch,Wire.Json,budget.Token);
            if(!response.IsSuccessStatusCode){log.Emit("database_log_upload_failed","warning",pending.Batch.TargetId,fields:[("httpStatus",(int)response.StatusCode)]);break;}
            await response.Content.LoadIntoBufferAsync(4096,budget.Token);
            var ack=await response.Content.ReadFromJsonAsync<BatchAcknowledgment>(Wire.Json,budget.Token);
            if(ack?.Acknowledged!=true||ack.BatchId!=pending.Batch.BatchId||ack.Mode!="database-events")break;
            file.Delete();
            }catch(Exception e) when(!cancel.IsCancellationRequested){log.Emit("database_log_upload_failed","warning",pending.Batch.TargetId,fields:[("errorType",e.GetType().Name)]);break;}
        }
        foreach(var target in targets)
        {
            if(!runner.DatabaseLogTargets().Contains(target))continue;
            if(new DirectoryInfo(spool).GetFiles().Sum(f=>f.Length)>=options.MaxSpoolMiB*1024L*1024L)
            {log.Emit("database_log_spool_full","warning",target.Id);break;}
            var state=Path.Combine(root,DatabaseEventPolicy.Hash(target.Id+"/"+target.Host+":"+target.Port)+".json");
            var checkpoint=File.Exists(state)?JsonSerializer.Deserialize<LogCheckpoint>(await File.ReadAllTextAsync(state,cancel),Wire.Json):null;
            try
            {
                using var budget=CancellationTokenSource.CreateLinkedTokenSource(cancel);budget.CancelAfter(TimeSpan.FromSeconds(24));
                var read=await (reader??new DatabaseLogReader()).Read(options,target,checkpoint,budget.Token);
                if(File.Exists(Path.Combine(root,"gap")))read=read with{Batch=read.Batch with{Coverage=read.Batch.Coverage.Select(c=>c with{Status="gap",Detail="日志缓存过期丢失过记录。"+c.Detail}).ToList()}};
                if(JsonSerializer.SerializeToUtf8Bytes(read.Batch,Wire.Json).Length>DatabaseEventPolicy.MaxBytes)
                    throw new InvalidOperationException("Database log payload limit; checkpoint retained.");
                // Durable spool first. A crash before checkpoint commit causes safe, deduplicated replay.
                Atomic(Path.Combine(spool,$"{DateTime.UtcNow:yyyyMMddHHmmssfffffff}-{read.Batch.BatchId}.json"),JsonSerializer.SerializeToUtf8Bytes(read,Wire.Json));
                Atomic(state,JsonSerializer.SerializeToUtf8Bytes(read.Checkpoint,Wire.Json));
                log.Emit("database_log_collected",target:target.Id,fields:[("count",read.Batch.Events.Count)]);
            }
            catch(Exception e) when(!cancel.IsCancellationRequested)
            {log.Emit("database_log_read_failed","warning",target.Id,fields:[("errorType",e.GetType().Name),("errorNumber",(e as Microsoft.Data.SqlClient.SqlException)?.Number)]);}
        }
    }
    public static void Atomic(string path,byte[] bytes)
    {
        using(var output=new FileStream(path+".tmp",FileMode.Create,FileAccess.Write,FileShare.None)){output.Write(bytes);output.Flush(true);}
        File.Move(path+".tmp",path,true);
    }
}
