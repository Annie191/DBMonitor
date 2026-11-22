using System.Globalization;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using DBMonitor.Contracts;
using Microsoft.Data.SqlClient;

namespace DBMonitor.Agent;

public sealed record LogPosition(DateTimeOffset Time,string Key="",string? FileName=null,long? Offset=null,long? ReadOffset=null);
public sealed record LogCheckpoint(string InstanceKey,LogPosition ErrorLog,LogPosition Xel);
public sealed record LogRead(DatabaseEventBatch Batch,LogCheckpoint Checkpoint);

// This connection and its time budgets are independent of performance collection.
public interface IDatabaseLogReader
{
    Task<LogRead> Read(AgentOptions options,SqlTarget target,LogCheckpoint? checkpoint,CancellationToken cancel);
}
public sealed class DatabaseLogReader(int connectTimeoutSeconds=5):IDatabaseLogReader
{
    public async Task<LogRead> Read(AgentOptions options,SqlTarget target,LogCheckpoint? checkpoint,CancellationToken cancel)
    {
        await using var db=new SqlConnection(new SqlConnectionStringBuilder{DataSource=$"tcp:{target.Host},{target.Port}",InitialCatalog="master",IntegratedSecurity=true,
            Encrypt=SqlConnectionEncryptOption.Mandatory,TrustServerCertificate=target.TrustServerCertificate,ConnectTimeout=connectTimeoutSeconds,ApplicationName="DBMonitor.DatabaseLogs"}.ConnectionString);
        await db.OpenAsync(cancel);
        using var identity=db.CreateCommand();identity.CommandTimeout=5;identity.CommandText="SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ServerName')),CONVERT(nvarchar(128),SERVERPROPERTY('ComputerNamePhysicalNetBIOS')),sqlserver_start_time,SYSDATETIMEOFFSET() FROM sys.dm_os_sys_info";
        string instance;DateTimeOffset boot,serverTime;TimeSpan offset;
        await using(var reader=await identity.ExecuteReaderAsync(cancel))
        {
            if(!await reader.ReadAsync(cancel))throw new InvalidOperationException("Missing SQL identity.");
            serverTime=reader.GetFieldValue<DateTimeOffset>(3);offset=serverTime.Offset;
            instance=DatabaseEventPolicy.InstanceKey(reader.GetString(0),reader.GetString(1),reader.GetDateTime(2).ToString("O"))!;
            boot=new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(2),DateTimeKind.Unspecified),offset).ToUniversalTime();
        }
        var now=DateTimeOffset.UtcNow;
        var reset=checkpoint is null||checkpoint.InstanceKey!=instance;
        if(checkpoint is null||reset)checkpoint=new(instance,new(now.AddMinutes(-5)),new(now.AddMinutes(-5)));
        List<DatabaseEvent> events=[];List<DatabaseSourceCoverage> coverage=[];
        var error=await Source("error_log",checkpoint.ErrorLog);var xel=await Source("system_health",checkpoint.Xel);
        return new(new(1,Guid.NewGuid(),options.CollectorId,target.Id,$"{target.Host}:{target.Port}",instance,DateTimeOffset.UtcNow,events,coverage.Select(c=>c with{Detail=c.Detail+$" SQL 服务器 UTC 偏移 {offset:c}。"}).ToList()),new(instance,error,xel));

        async Task<LogPosition> Source(string source,LogPosition saved)
        {
            var start=saved.Time;var position=saved;var gap=reset||start<now.AddHours(-24)||source=="system_health"&&saved.FileName is null;
            if(start<now.AddHours(-24)){start=now.AddHours(-24);position=new(start);}
            if(start<boot){start=boot;position=new(start);gap=true;}
            var until=serverTime.ToUniversalTime().AddSeconds(-2);
            if(until<start)until=start;
            var rangeLimited=source=="error_log"&&until-start>TimeSpan.FromMinutes(10);
            if(rangeLimited)until=start.AddMinutes(10);
            try
            {
                using var command=db.CreateCommand();command.CommandTimeout=8;
                command.Parameters.AddWithValue("@from",start.UtcDateTime);command.Parameters.AddWithValue("@to",until.UtcDateTime);
                command.Parameters.AddWithValue("@key",position.Key);
                command.Parameters.AddWithValue("@fileCursor",(object?)position.FileName??DBNull.Value);
                command.Parameters.AddWithValue("@offsetCursor",(object?)position.Offset??DBNull.Value);
                command.Parameters.AddWithValue("@readOffset",(object?)position.ReadOffset??DBNull.Value);
                command.CommandText=source=="error_log"?ErrorLogSql:XelSql;
                var count=0;var unavailable=false;var truncated=false;var byteLimited=false;
                await using(var reader=await command.ExecuteReaderAsync(cancel))
                {
                    while(await reader.ReadAsync(cancel))
                    {
                        if(reader.GetName(0)=="unavailable"){unavailable=true;break;}
                        var time=DateTime.SpecifyKind(reader.GetDateTime(0),DateTimeKind.Utc);var key=reader.GetString(1);
                        if(count++>=40)break;
                        DatabaseEvent? item;
                        if(source=="error_log")
                        {
                            var text=reader.GetString(3);var process=reader.GetString(2);
                            var match=System.Text.RegularExpressions.Regex.Match(text,@"(?i)(?:Error|错误)\s*[:：]\s*(\d{3,5})",System.Text.RegularExpressions.RegexOptions.None,TimeSpan.FromMilliseconds(100));
                            item=new(DatabaseEventPolicy.Hash(source+"/"+key+"/"+time.ToString("O")),source,"error_log",time,DatabaseEventPolicy.CleanMessage(text),ErrorNumber:match.Success?int.Parse(match.Groups[1].Value):null,SessionId:process[..Math.Min(process.Length,32)],Truncated:text.Length>8192);
                        }
                        else item=ParseXel(key,reader.GetString(2),time);
                        if(item is not null){
                            item=BoundEvent(item);
                            if(JsonSerializer.SerializeToUtf8Bytes(events.Append(item),Wire.Json).Length>400*1024){byteLimited=true;break;}
                            events.Add(item);truncated|=item.Truncated;
                        }
                        if(source=="system_health"){
                            var file=reader.GetString(3);var fileOffset=reader.GetInt64(4);
                            var readOffset=file==position.FileName?(fileOffset==position.Offset?position.ReadOffset:position.Offset):null;
                            position=new(time>position.Time?time:position.Time,key,file,fileOffset,readOffset);
                        }else position=new(time,key);
                    }
                }
                var partial=count>40||byteLimited;
                if(!partial&&!unavailable)position=source=="system_health"?position with{Time=until}:new(until);
                coverage.Add(new(source,unavailable?"unavailable":gap?"gap":partial||truncated||rangeLimited?"partial":"ok",start,partial?position.Time:until,
                    unavailable?"未找到正在运行的 system_health event_file 目标。":gap?"首次接入、启动代次改变或积压超过 24 小时，较早记录不保证完整。":partial?"本页达到条数或载荷上限；下一轮从持久化游标继续。":truncated?"已读取；部分原始事件超过大小限制，保留标记。":rangeLimited?"Error Log 积压按最多 10 分钟一段追赶；尚未覆盖到当前时间。":
                    source=="error_log"?"已查询当前及上一份 Error Log；频繁轮转、删除或本地时区夏令时变化可能留下缺口。":"已查询 system_health 当前目录中保留的 XEL；轮转已删除的文件无法恢复。"));
                return unavailable?saved:position;
            }
            catch(Exception e) when(e is SqlException or XmlException or InvalidOperationException)
            {
                var number=(e as SqlException)?.Number;var fileRetry=source=="system_health"&&saved.FileName is not null&&number is not (229 or 297 or 300);coverage.Add(new(source,fileRetry?"gap":number is 229 or 297 or 300?"permission_denied":"error",start,until,
                    fileRetry?"XEL 文件游标不可读，可能已轮转删除；下一轮重新发现保留文件，较早记录可能缺失。":"采集未成功；请核对数据库日志读取权限、XE 文件保留和 Agent 日志。游标未推进。",number));return fileRetry?saved with{FileName=null,Offset=null,ReadOffset=null,Key=""}:saved;
            }
        }
    }
    public static DatabaseEvent BoundEvent(DatabaseEvent e)
    {
        if(e.Sessions is null)return e;
        e=e with{Sessions=e.Sessions.OrderByDescending(s=>s.GetValueOrDefault("is_victim")=="true").ToList()};
        while(e.Sessions!.Count>0&&JsonSerializer.SerializeToUtf8Bytes(e,Wire.Json).Length>64*1024)e=e with{Sessions=e.Sessions.Take(e.Sessions.Count-1).ToList(),Truncated=true};
        return e;
    }
    public static DatabaseEvent? ParseXel(string key,string xml,DateTimeOffset? eventTime=null)
    {
        if(xml.Length>262144)return new(DatabaseEventPolicy.Hash("xel/"+key),"system_health","oversize_event",eventTime??DateTimeOffset.UtcNow,"XEL 原始事件超过 256 KiB，未解析。",Truncated:true);
        using var reader=XmlReader.Create(new StringReader(xml),new XmlReaderSettings{DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,MaxCharactersInDocument=262144});
        var root=XElement.Load(reader);var name=(string?)root.Attribute("name")??"unknown";
        if(!DateTimeOffset.TryParse((string?)root.Attribute("timestamp"),CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal,out var time))throw new XmlException("Missing event UTC timestamp.");
        var selected=new[]{"xml_deadlock_report","error_reported","scheduler_monitor_non_yielding_ring_buffer_record","sp_server_diagnostics_component_result","connectivity_ring_buffer_record","security_error_ring_buffer_record"};
        if(!selected.Contains(name))return null;
        var sessions=new List<Dictionary<string,string>>();var truncated=false;
        var message=name+"：system_health 已记录此事件；是否与本告警相关需结合时间和实例判断。";
        if(name=="xml_deadlock_report")
        {
            var victims=root.Descendants("victimProcess").Select(e=>(string?)e.Attribute("id")).ToHashSet();
            var processes=root.Descendants("process-list").Elements("process").ToArray();truncated=processes.Length>20;
            foreach(var p in processes.Take(20))
            {
                var row=new Dictionary<string,string>();
                foreach(var pair in new[]{("id","process_id"),("spid","session_id"),("currentdbname","database_name"),("currentdb","database_id"),("loginname","login_name"),("hostname","host_name"),("clientapp","program_name"),("hostpid","host_process_id"),("waitresource","wait_resource"),("waittime","wait_time"),("lockMode","lock_mode"),("isolationlevel","isolation_level"),("status","status")})
                    if(p.Attribute(pair.Item1) is {} attr){var clean=DatabaseEventPolicy.CleanMessage(attr.Value);row[pair.Item2]=clean[..Math.Min(clean.Length,512)];}
                row["is_victim"]=victims.Contains((string?)p.Attribute("id"))?"true":"false";
                var frames=string.Join("\n",p.Descendants("frame").Select(f=>f.Value).Where(s=>!string.IsNullOrWhiteSpace(s)&&s.Trim()!="unknown"));
                var sql=frames.Length>0?frames:p.Element("inputbuf")?.Value??"";
                row["sql_text"]=SqlTextPrivacy.Sanitize(sql);truncated|=sql.Length>1024;row["sql_source"]="deadlock_event";sessions.Add(row);
            }
            message="XEL 死锁报告；参与者 "+processes.Length+"；资源："+string.Join("; ",root.Descendants("resource-list").Elements().Select(e=>e.Name.LocalName+" "+string.Join(" ",e.Attributes().Where(a=>a.Name.LocalName is "dbid" or "objectname" or "indexname" or "mode").Select(a=>a.ToString()))));
        }
        else
        {
            // Deliberately project known fields; arbitrary XML may contain SQL or credentials.
            var fields=root.Elements("data").Where(d=>(string?)d.Attribute("name") is "error_number" or "severity" or "state" or "message" or "component" or "component_type");
            message+="\n"+string.Join("\n",fields.Select(d=>(string?)d.Attribute("name")+": "+(d.Element("text")??d.Element("value"))?.Value));
        }
        var error=root.Elements("data").FirstOrDefault(d=>(string?)d.Attribute("name")=="error_number")?.Element("value")?.Value;
        return new(DatabaseEventPolicy.Hash("xel/"+key),"system_health",name,time.ToUniversalTime(),DatabaseEventPolicy.CleanMessage(message),ErrorNumber:int.TryParse(error,out var n)?n:null,Sessions:sessions,Truncated:truncated||message.Length>8192);
    }
    // The row identity preserves repeated identical messages using an occurrence ordinal.
    // Archive 1 is read first: overlap after log rotation deduplicates against archive 0.
    public const string ErrorLogSql="""
        SET NOCOUNT ON;
        DECLARE @offset nvarchar(6)=DATENAME(TZOFFSET,SYSDATETIMEOFFSET());
        DECLARE @lo datetime=CONVERT(datetime,SWITCHOFFSET(TODATETIMEOFFSET(@from,'+00:00'),@offset)),@hi datetime=CONVERT(datetime,SWITCHOFFSET(TODATETIMEOFFSET(@to,'+00:00'),@offset));
        CREATE TABLE #log(LogDate datetime,ProcessInfo nvarchar(50),[Text] nvarchar(max));
        CREATE TABLE #archives(ArchiveNumber int,LogDate datetime,LogSize bigint);
        INSERT #archives EXEC master.sys.sp_enumerrorlogs;
        IF EXISTS(SELECT 1 FROM #archives WHERE ArchiveNumber=1) INSERT #log EXEC master.dbo.xp_readerrorlog 1,1,NULL,NULL,@lo,@hi,N'asc';
        INSERT #log EXEC master.dbo.xp_readerrorlog 0,1,NULL,NULL,@lo,@hi,N'asc';
        WITH hashed AS(SELECT CONVERT(datetime2(7),SWITCHOFFSET(TODATETIMEOFFSET(LogDate,@offset),'+00:00')) t,ProcessInfo,[Text],CONVERT(varchar(64),HASHBYTES('SHA2_256',CONVERT(varbinary(max),ProcessInfo+N'|'+[Text])),2) h FROM #log),
        numbered AS(SELECT *,ROW_NUMBER() OVER(PARTITION BY t,h ORDER BY (SELECT NULL)) rn FROM hashed),
        keyed AS(SELECT *,h+RIGHT('0000000000'+CONVERT(varchar(10),rn),10) k FROM numbered)
        SELECT TOP(41) t,k,ProcessInfo,LEFT([Text],8193) FROM keyed WHERE t>@from OR (t=@from AND k>@key) ORDER BY t,k;
        """;
    public const string XelSql="""
        SET NOCOUNT ON;
        DECLARE @file nvarchar(1024)=(SELECT TRY_CAST(t.target_data AS xml).value('(EventFileTarget/File/@name)[1]','nvarchar(1024)') FROM sys.dm_xe_sessions s JOIN sys.dm_xe_session_targets t ON s.address=t.event_session_address WHERE s.name='system_health' AND t.target_name='event_file');
        IF @file IS NULL BEGIN SELECT 1 unavailable; RETURN; END;
        DECLARE @slash int=CHARINDEX(N'\',REVERSE(@file));
        IF @slash=0 SET @slash=CHARINDEX(N'/',REVERSE(@file));
        IF @slash=0 THROW 50001,'Cannot determine XE directory',1;
        IF @fileCursor IS NOT NULL SET @file=LEFT(@file,LEN(@file)-@slash+1)+N'system_health*.xel';
        WITH tail AS(
            SELECT TOP(CASE WHEN @fileCursor IS NULL THEN 200 ELSE 2147483647 END) file_name,file_offset,event_data
            FROM sys.fn_xe_file_target_read_file(@file,NULL,@fileCursor,@readOffset)
            WHERE @offsetCursor IS NULL OR file_name>@fileCursor OR file_offset>=@offsetCursor
            ORDER BY file_name DESC,file_offset DESC
        ), events AS(SELECT file_name,file_offset,event_data,TRY_CONVERT(datetimeoffset(7),TRY_CAST(event_data AS xml).value('(/event/@timestamp)[1]','nvarchar(64)')) at FROM tail),
        keyed AS(SELECT CONVERT(datetime2(7),SWITCHOFFSET(at,'+00:00')) t,CONVERT(varchar(64),HASHBYTES('SHA2_256',CONVERT(varbinary(max),file_name+N'|'+CONVERT(nvarchar(30),file_offset)+N'|'+event_data)),2) k,event_data,file_name,file_offset FROM events)
        SELECT TOP(41) t,k,LEFT(event_data,262145),file_name,file_offset FROM keyed
        WHERE (@fileCursor IS NULL AND t>=@from AND t<=@to) OR
          (@fileCursor IS NOT NULL AND (file_name>@fileCursor OR (file_name=@fileCursor AND (file_offset>@offsetCursor OR (file_offset=@offsetCursor AND k>@key)))))
        ORDER BY file_name,file_offset,k;
        """;
}
