using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace DBMonitor.Contracts;

public sealed record DatabaseEvent(string Key,string Source,string Name,DateTimeOffset EventTime,
    string Message,string? DatabaseName=null,int? ErrorNumber=null,string? SessionId=null,
    List<Dictionary<string,string>>? Sessions=null,bool Truncated=false);
public sealed record DatabaseSourceCoverage(string Source,string Status,DateTimeOffset From,DateTimeOffset To,
    string Detail,int? ErrorNumber=null);
public sealed record DatabaseEventBatch(int SchemaVersion,Guid BatchId,string CollectorId,string TargetId,string Endpoint,
    string InstanceKey,DateTimeOffset CollectedAt,List<DatabaseEvent> Events,List<DatabaseSourceCoverage> Coverage);
public sealed record StoredDatabaseEvent(DatabaseEvent Event,string InstanceKey,string CollectorId,DateTimeOffset CollectedAt,DateTimeOffset ReceivedAt);

public static class DatabaseEventPolicy
{
    public const int MaxEvents=100,MaxBytes=512*1024;
    public static readonly string[] Sources=["error_log","system_health"];
    static readonly string[] SessionFields=["process_id","session_id","database_name","database_id","login_name","host_name","program_name","host_process_id","wait_resource","wait_time","lock_mode","isolation_level","status","is_victim","sql_text","sql_source"];
    public static string Hash(string value)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    public static string? InstanceKey(string? server,string? host,string? boot)
    {
        if(string.IsNullOrWhiteSpace(server)||string.IsNullOrWhiteSpace(host)||!DateTime.TryParse(boot,CultureInfo.InvariantCulture,DateTimeStyles.None,out var time))return null;
        return Hash(server.Trim().ToUpperInvariant()+"\n"+host.Trim().ToUpperInvariant()+"\n"+time.Ticks);
    }
    public static string CleanMessage(string text)
    {
        // Free-form logs remain sensitive even after best-effort credential removal.
        text=Regex.Replace(text,@"(?i)\b(password|pwd|access_token|authorization)\s*[:=]\s*([^;\s]+)","$1=[redacted]",RegexOptions.None,TimeSpan.FromMilliseconds(100));
        text=new string(text.Where(c=>!char.IsControl(c)||c is '\n' or '\t').ToArray());
        return text[..Math.Min(8192,text.Length)];
    }
    public static bool Valid(DatabaseEventBatch b,DateTimeOffset now)
    {
        bool Hex(string? v)=>v is {Length:64}&&v.All(Uri.IsHexDigit);
        bool Small(string? v,int n)=>v is not null&&v.Length<=n;
        if(b.SchemaVersion!=1||b.BatchId==Guid.Empty||!Small(b.CollectorId,80)||!Small(b.TargetId,80)||!Small(b.Endpoint,300)||!Hex(b.InstanceKey)||
            b.CollectedAt>now.AddMinutes(5)||b.CollectedAt<now.AddHours(-25)||b.Events is null||b.Events.Count>MaxEvents||b.Coverage is null||b.Coverage.Count>2)return false;
        if(b.Coverage.Select(c=>c?.Source).Distinct().Count()!=b.Coverage.Count)return false;
        return b.Events.All(e=>e is not null&&Hex(e.Key)&&Sources.Contains(e.Source)&&Small(e.Name,100)&&Small(e.Message,8192)&&
            e.EventTime<=b.CollectedAt.AddSeconds(30)&&e.EventTime>=b.CollectedAt.AddDays(-2)&&
            (e.DatabaseName is null||Small(e.DatabaseName,128))&&(e.SessionId is null||Small(e.SessionId,32))&&
            (e.Sessions is null||e.Sessions.Count<=20&&e.Sessions.All(s=>s is not null&&s.Count<=20&&s.All(p=>Small(p.Key,40)&&Small(p.Value,1024)))))&&
            b.Coverage.All(c=>c is not null&&Sources.Contains(c.Source)&&c.Status is "ok" or "partial" or "unavailable" or "permission_denied" or "gap" or "error"&&
                Small(c.Detail,1000)&&c.From<=c.To&&c.To<=b.CollectedAt.AddSeconds(30)&&c.From>=b.CollectedAt.AddDays(-2));
    }
    public static DatabaseEvent Clean(DatabaseEvent e)=>e with{Message=CleanMessage(e.Message),Sessions=e.Sessions?.Select(s=>s.Where(p=>SessionFields.Contains(p.Key)).ToDictionary(p=>p.Key,p=>p.Key=="sql_text"?SqlTextPrivacy.Sanitize(p.Value):CleanMessage(p.Value))).ToList()};
}
