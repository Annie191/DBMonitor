using System.Text.Json;
using System.Text.RegularExpressions;

namespace DBMonitor.Contracts;

public sealed record DiagnosticEvent(Guid Id,DateTimeOffset Time,string Component,string Level,string Code,string CollectorId,string TargetId,string BatchId,Dictionary<string,string> Fields)
{
    public static readonly string[] AllowedFields=["query","errorType","errorNumber","httpStatus","durationMs","count","queued","revision","host","version","sourceCollector","previousCollector","reason","mode","databaseType"];
    public bool Valid()=>Id!=Guid.Empty&&Time>=DateTimeOffset.UtcNow.AddDays(-14)&&Time<=DateTimeOffset.UtcNow.AddMinutes(5)&&Component is "agent" or "receiver" or "portal"&&Level is "info" or "warning" or "error"&&Regex.IsMatch(Code??"","^[a-z][a-z0-9_]{0,63}$")&&new[]{CollectorId,TargetId,BatchId}.All(v=>v is not null&&v.Length<=80&&!v.Any(char.IsControl))&&Fields is not null&&Fields.Count<=15&&Fields.All(f=>AllowedFields.Contains(f.Key)&&f.Value is not null&&f.Value.Length<=160&&!f.Value.Any(char.IsControl));
}
public sealed class DiagnosticLog
{
    readonly object gate=new();readonly string directory,component,collector;readonly bool spool;
    readonly Action<DiagnosticEvent>? central;
    public DiagnosticLog(string directory,string component,string collector="",bool spool=false,Action<DiagnosticEvent>? central=null){this.directory=directory;this.component=component;this.collector=collector;this.spool=spool;this.central=central;}
    public void Emit(string code,string level="info",string target="",string batch="",params(string,object?)[] fields)
    {
        var clean=fields.Where(f=>DiagnosticEvent.AllowedFields.Contains(f.Item1)).ToDictionary(f=>f.Item1,f=>new string((f.Item2?.ToString()??"").Where(c=>!char.IsControl(c)).Take(160).ToArray()));
        var e=new DiagnosticEvent(Guid.NewGuid(),DateTimeOffset.UtcNow,component,level,code,collector,target,batch,clean);
        if(!e.Valid())return;
        lock(gate)
        {
            try
            {
                Directory.CreateDirectory(directory);var files=new DirectoryInfo(directory).GetFiles("*.jsonl").OrderBy(f=>f.Name,StringComparer.Ordinal).ToList();var current=files.LastOrDefault();
                var path=current is not null&&current.Length<5*1024*1024&&current.LastWriteTimeUtc>DateTime.UtcNow.AddDays(-1)?current.FullName:Path.Combine(directory,$"{DateTime.UtcNow:yyyyMMddTHHmmssfffffff}-{Guid.NewGuid():N}.jsonl");
                File.AppendAllText(path,JsonSerializer.Serialize(e,Wire.Json)+Environment.NewLine);
                foreach(var file in new DirectoryInfo(directory).GetFiles("*.jsonl").OrderByDescending(f=>f.Name,StringComparer.Ordinal).Skip(10))file.Delete();
                foreach(var file in new DirectoryInfo(directory).GetFiles("*.jsonl").Where(f=>f.LastWriteTimeUtc<DateTime.UtcNow.AddDays(-14)))file.Delete();
                if(spool)
                {
                    var pending=Path.Combine(directory,"pending");Directory.CreateDirectory(pending);var path2=Path.Combine(pending,$"{e.Time:yyyyMMddTHHmmssfffffff}-{e.Id}.json");File.WriteAllText(path2,JsonSerializer.Serialize(e,Wire.Json));
                    foreach(var file in new DirectoryInfo(pending).GetFiles("*.json").OrderByDescending(f=>f.Name,StringComparer.Ordinal).Skip(2000))file.Delete();
                }
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){Console.Error.WriteLine($"Diagnostic file unavailable ({ex.GetType().Name}); event={code}");}
            try{central?.Invoke(e);}catch(Exception ex){Console.Error.WriteLine($"Central diagnostic unavailable ({ex.GetType().Name}); event={code}");}
        }
    }
    public (string Path,DiagnosticEvent Event)[] Pending()
    {
        lock(gate){var pending=Path.Combine(directory,"pending");if(!Directory.Exists(pending))return [];List<(string,DiagnosticEvent)> result=[];foreach(var file in new DirectoryInfo(pending).GetFiles("*.json").OrderBy(f=>f.Name,StringComparer.Ordinal).Take(50))try{var e=JsonSerializer.Deserialize<DiagnosticEvent>(File.ReadAllText(file.FullName),Wire.Json);if(e?.Valid()==true)result.Add((file.FullName,e));else file.Delete();}catch(JsonException){file.Delete();}return result.ToArray();}
    }
    public void Acknowledge(IEnumerable<(string Path,DiagnosticEvent Event)> pending){lock(gate)foreach(var p in pending)File.Delete(p.Path);}
}
