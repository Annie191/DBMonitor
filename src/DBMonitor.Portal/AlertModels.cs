using System.Text.Json;
using System.Text.RegularExpressions;
using MimeKit;

namespace DBMonitor.Portal;

public sealed record AlertRule(string Id, string Name, bool Enabled, string Severity, double Threshold, int TriggerSamples, int RecoverySamples, bool Notify)
{
    public static List<AlertRule> Defaults() => [
        new("stale", "采集数据过期", true, "critical", 180, 1, 1, true),
        new("connection", "数据库连接失败", true, "critical", 0, 2, 2, true),
        new("query", "监控查询失败", true, "warning", 0, 2, 2, true),
        new("database", "数据库状态异常", true, "critical", 0, 2, 2, true),
        new("ag_replica", "AG 副本健康异常", true, "critical", 0, 2, 2, true),
        new("ag_database", "AG 数据库同步异常", true, "critical", 0, 2, 2, true),
        new("blocking", "请求持续锁等待", true, "warning", 10, 1, 1, true),
        new("write_latency", "文件写延迟偏高", true, "warning", 20, 3, 2, true),
        new("read_latency", "文件读延迟偏高", true, "warning", 20, 3, 2, true),
        new("file_write_spike", "单文件写延迟突增", true, "warning", 100, 1, 2, true),
        new("file_read_spike", "单文件读延迟突增", true, "warning", 100, 1, 2, true),
        new("io_wait", "数据库 I/O 或日志等待偏长", true, "warning", 5, 1, 2, true),
        new("request_duration", "应用请求执行时间偏长", true, "warning", 15, 1, 2, true),
        new("deadlock", "检测到数据库死锁", true, "warning", 1, 1, 2, true),
        new("long_io", "持续未完成 I/O", true, "critical", 15000, 1, 2, true),
        new("disk_space", "磁盘剩余空间不足", true, "warning", 20, 2, 2, true),
        new("disk_critical", "磁盘空间即将耗尽", true, "critical", 10, 1, 2, true),
        new("mysql_replication", "MySQL 复制线程异常", true, "critical", 0, 1, 2, true),
        new("mysql_replication_lag", "MySQL 复制延迟偏高", true, "warning", 60, 2, 2, true),
        new("backup_full", "全量备份超期或缺失", true, "critical", 0, 1, 1, true),
        new("backup_diff", "差异备份超期或缺失", true, "warning", 0, 1, 1, true),
        new("backup_log", "日志备份超期或缺失", true, "critical", 0, 1, 1, true),
        new("backup_job_failed", "备份作业失败或取消", true, "critical", 0, 1, 1, true),
        new("backup_job_slow", "备份作业运行过久", true, "warning", 0, 1, 1, true),
        new("backup_job_disabled", "备份作业禁用或缺失", true, "warning", 0, 1, 1, true),
        new("backup_agent", "备份调度服务未运行", true, "critical", 0, 1, 1, true),
        new("backup_slow", "数据库备份请求运行过久", true, "warning", 0, 1, 1, true)
    ];
}
public sealed record AlertSignal(string RuleId, string TargetId, string TargetName, bool? Bad, double? Value, string Detail, IReadOnlyList<AlertEvidence>? Evidence=null,DateTimeOffset? ObservedAt=null,DeadlockWindow? DeadlockWindow=null,string? Scope=null);
public sealed record AlertCondition(string Key, string RuleId, string TargetId, string TargetName, int BadCount, int GoodCount, string? FirstBad, string? IncidentId, string LastSample);
public sealed record AlertMessage(string DeliveryId, string IncidentId, string Transition, string Severity, string Target, string Rule, string Detail, DateTimeOffset Time, long ChannelVersion = 0, string TargetId = "", string ChannelName = "");
public sealed record DeliveryWork(string Id, string ChannelId, string Recipient, AlertMessage Message, int Attempt);
public sealed record DeliveryResult(string Status, string Code, string? ProviderId = null, int? RetryAfterSeconds = null);
public interface INotificationTransport
{
    Task<DeliveryResult> Send(ChannelSettings channel, string recipient, AlertMessage message, CancellationToken cancellation);
}
public static class AlertJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    public static string Write<T>(T value) => JsonSerializer.Serialize(value, Options);
    public static T Read<T>(string value) => JsonSerializer.Deserialize<T>(value, Options)!;
    public static string Time(DateTimeOffset value) => value.ToUniversalTime().ToString("O");
}
