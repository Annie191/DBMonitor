using DBMonitor.Contracts;
using System.Text.Json;

namespace DBMonitor.Agent;

public static class BackupPayload
{
    public static QueryResult BoundQuery(string name,List<Dictionary<string,object?>> rows)
    {
            var truncated=name switch {
                "backup_inventory"=>rows.Count>200,
                "backup_running"=>rows.Count>50,
                "backup_jobs"=>rows.Count(r=>r.GetValueOrDefault("row_kind")?.ToString()=="job")>200,
                _=>false
            };
            if(name=="backup_history"&&rows.Count>100){rows.RemoveAt(rows.Count-1);rows[0]["history_limited"]=true;}
            if(name=="backup_jobs")
            {
                var runs=rows.Where(r=>r.GetValueOrDefault("row_kind")?.ToString()=="run").ToList();
                if(runs.Count>200){rows.Remove(runs[^1]);var marker=rows.FirstOrDefault(r=>r.GetValueOrDefault("row_kind")?.ToString()=="service");if(marker is not null)marker["history_limited"]=true;}
            }
            var limit=name=="backup_inventory"?128*1024:name=="backup_jobs"?192*1024:64*1024;
            while(rows.Count>0&&System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(rows,Wire.Json).Length>limit){rows.RemoveAt(rows.Count-1);truncated=true;}
            return new(name,truncated?"truncated":"ok",null,rows);
    }
    public static SampleBatch Fit(SampleBatch batch)
    {
        if(JsonSerializer.SerializeToUtf8Bytes(batch,Wire.Json).Length<=Wire.MaxBatchBytes)return batch;
        foreach(var name in new[]{"backup_history","backup_jobs","backup_inventory","backup_running"})
            foreach(var target in batch.Targets.OrderByDescending(t=>t.Queries.FirstOrDefault(q=>q.Name==name)?.Rows.Count??0).ToArray())
            {
                if(!target.Queries.Any(q=>q.Name==name&&q.Rows.Count>0))continue;
                batch=batch with{Targets=batch.Targets.Select(t=>t.Id!=target.Id?t:t with{Queries=t.Queries.Select(q=>q.Name!=name?q:q with{Status="payload_limited",Rows=[]}).ToList()}).ToList()};
                if(JsonSerializer.SerializeToUtf8Bytes(batch,Wire.Json).Length<=Wire.MaxBatchBytes)return batch;
            }
        return batch;
    }
}
