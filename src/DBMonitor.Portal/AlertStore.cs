using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;

namespace DBMonitor.Portal;

public sealed partial class AlertStore
{
    readonly string connectionString;
    readonly IDataProtector protector;
    readonly PortalSettings portalSettings;
    public const int RetentionDays = 90;
    public AlertStore(PortalSettings settings, IDataProtectionProvider protection)
    {
        portalSettings = settings;
        connectionString = new SqliteConnectionStringBuilder { DataSource = Path.Combine(settings.StateDirectory, "alerts.db"), DefaultTimeout = 5 }.ToString();
        protector = protection.CreateProtector("DBMonitor.NotificationSecrets.v1");
        using var db = Open();
        Run(db, null, """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS backup_policies(target_id TEXT PRIMARY KEY,config TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS backup_import(target_id TEXT PRIMARY KEY,config TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS backup_runs(target_id TEXT NOT NULL,event_key TEXT NOT NULL,job_id TEXT NOT NULL,recorded_at TEXT NOT NULL,config TEXT NOT NULL,PRIMARY KEY(target_id,event_key));
            CREATE INDEX IF NOT EXISTS backup_run_time ON backup_runs(target_id,recorded_at DESC);
            CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY,value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS channels(id TEXT PRIMARY KEY,config TEXT NOT NULL,secret TEXT);
            CREATE TABLE IF NOT EXISTS channel_material(id TEXT PRIMARY KEY,certificate TEXT);
            CREATE TABLE IF NOT EXISTS notification_probes(id TEXT PRIMARY KEY,report TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS rules(id TEXT PRIMARY KEY,config TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS conditions(key TEXT PRIMARY KEY,config TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS incidents(id TEXT PRIMARY KEY,condition_key TEXT NOT NULL,target_id TEXT NOT NULL,target_name TEXT NOT NULL,rule_id TEXT NOT NULL,title TEXT NOT NULL,severity TEXT NOT NULL,first_seen TEXT NOT NULL,triggered_at TEXT NOT NULL,last_seen TEXT NOT NULL,resolved_at TEXT,ack_at TEXT,ack_by TEXT,detail TEXT NOT NULL,value REAL,backfilled INTEGER NOT NULL);
            CREATE UNIQUE INDEX IF NOT EXISTS one_active_condition ON incidents(condition_key) WHERE resolved_at IS NULL;
            CREATE INDEX IF NOT EXISTS incident_time ON incidents(triggered_at DESC);
            CREATE INDEX IF NOT EXISTS incident_target ON incidents(target_id,triggered_at DESC);
            CREATE TABLE IF NOT EXISTS events(id TEXT PRIMARY KEY,incident_id TEXT NOT NULL,time TEXT NOT NULL,kind TEXT NOT NULL,detail TEXT NOT NULL,actor TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS event_incident ON events(incident_id,time);
            CREATE TABLE IF NOT EXISTS pending_deadlock_windows(condition_key TEXT,start_at TEXT,payload TEXT,PRIMARY KEY(condition_key,start_at));
            CREATE TABLE IF NOT EXISTS incident_instances(incident_id TEXT,instance_key TEXT,PRIMARY KEY(incident_id,instance_key));
            CREATE TABLE IF NOT EXISTS incident_logs(incident_id TEXT,event_key TEXT,payload TEXT,PRIMARY KEY(incident_id,event_key));
            CREATE TABLE IF NOT EXISTS incident_diagnosis(incident_id TEXT PRIMARY KEY,coverage TEXT,metrics TEXT);
            CREATE TABLE IF NOT EXISTS deadlock_windows(incident_id TEXT NOT NULL,target_id TEXT NOT NULL,instance_key TEXT NOT NULL,source TEXT NOT NULL,endpoint TEXT NOT NULL,start_at TEXT NOT NULL,end_at TEXT NOT NULL,PRIMARY KEY(incident_id,start_at,end_at));
            CREATE INDEX IF NOT EXISTS deadlock_window_lookup ON deadlock_windows(target_id,instance_key,end_at);
            CREATE TABLE IF NOT EXISTS incident_evidence(incident_id TEXT NOT NULL,evidence_key TEXT NOT NULL,observed_at TEXT NOT NULL,kind TEXT NOT NULL,payload TEXT NOT NULL,PRIMARY KEY(incident_id,evidence_key));
            CREATE INDEX IF NOT EXISTS evidence_time ON incident_evidence(incident_id,observed_at);
            CREATE TABLE IF NOT EXISTS deliveries(id TEXT PRIMARY KEY,event_id TEXT NOT NULL,incident_id TEXT NOT NULL,channel_id TEXT NOT NULL,recipient TEXT NOT NULL,message TEXT NOT NULL,status TEXT NOT NULL,attempts INTEGER NOT NULL DEFAULT 0,created_at TEXT NOT NULL,updated_at TEXT NOT NULL,next_attempt TEXT NOT NULL,result_code TEXT,provider_id TEXT,UNIQUE(event_id,channel_id,recipient));
            CREATE INDEX IF NOT EXISTS delivery_pending ON deliveries(status,next_attempt);
            CREATE TABLE IF NOT EXISTS audit(id TEXT PRIMARY KEY,time TEXT NOT NULL,actor TEXT NOT NULL,action TEXT NOT NULL,subject TEXT NOT NULL);
            """);
        foreach (var rule in AlertRule.Defaults()) Run(db, null, "INSERT OR IGNORE INTO rules VALUES($id,$json)", ("$id", rule.Id), ("$json", AlertJson.Write(rule)));
        foreach (var id in new[] { "email", "sms" }) Run(db, null, "INSERT OR IGNORE INTO channels VALUES($id,$json,NULL)", ("$id", id), ("$json", AlertJson.Write(new ChannelSettings { Id = id, MinimumSeverity = id == "sms" ? "critical" : "warning" })));
        Run(db, null, "INSERT OR IGNORE INTO meta VALUES('created_at',$time)", ("$time", AlertJson.Time(DateTimeOffset.UtcNow)));
    }
    public SqliteConnection Open() { var db = new SqliteConnection(connectionString); db.Open(); return db; }
    internal static int Run(SqliteConnection db, SqliteTransaction? tx, string sql, params (string, object?)[] args)
    {
        using var command = Command(db, tx, sql, args); return command.ExecuteNonQuery();
    }
    internal static SqliteCommand Command(SqliteConnection db, SqliteTransaction? tx, string sql, params (string, object?)[] args)
    {
        var cmd = db.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = sql;
        foreach (var (key, value) in args) cmd.Parameters.AddWithValue(key, value ?? DBNull.Value); return cmd;
    }
    internal static List<Dictionary<string, object?>> Read(SqliteConnection db, SqliteTransaction? tx, string sql, params (string, object?)[] args)
    {
        using var command = Command(db, tx, sql, args); using var reader = command.ExecuteReader(); var rows = new List<Dictionary<string, object?>>();
        while (reader.Read()) { var row = new Dictionary<string, object?>(); for (var i = 0; i < reader.FieldCount; i++) row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i); rows.Add(row); } return rows;
    }
    public string? Meta(string key) { using var db = Open(); return Read(db, null, "SELECT value FROM meta WHERE key=$key", ("$key", key)).FirstOrDefault()?["value"] as string; }
    public void SetMeta(string key, string value) { using var db = Open(); SetMeta(db, null, key, value); }
    internal static void SetMeta(SqliteConnection db, SqliteTransaction? tx, string key, string value) => Run(db, tx, "INSERT INTO meta VALUES($key,$value) ON CONFLICT(key) DO UPDATE SET value=excluded.value", ("$key", key), ("$value", value));
    public List<AlertRule> Rules() { using var db = Open(); return Read(db, null, "SELECT config FROM rules ORDER BY rowid").Select(r => AlertJson.Read<AlertRule>((string)r["config"]!)).ToList(); }
    void Audit(SqliteConnection db, SqliteTransaction? tx, string actor, string action, string subject) => Run(db, tx, "INSERT INTO audit VALUES($id,$time,$actor,$action,$subject)", ("$id", Guid.NewGuid().ToString()), ("$time", AlertJson.Time(DateTimeOffset.UtcNow)), ("$actor", actor), ("$action", action), ("$subject", subject));
    public void SaveRules(List<AlertRule> rules, string actor)
    {
        var defaults = AlertRule.Defaults();
        if (rules.Count != defaults.Count || rules.Select(r => r.Id).Distinct().Count() != defaults.Count || rules.Any(r => !defaults.Any(d => d.Id == r.Id) || r.Severity is not ("warning" or "critical") || r.TriggerSamples is < 1 or > 10 || r.RecoverySamples is < 1 or > 10 || !double.IsFinite(r.Threshold) || r.Threshold < 0 || r.Threshold > 86400 || (r.Id == "stale" && (r.Threshold < 120 || r.TriggerSamples != 1 || r.RecoverySamples != 1)))) throw new ArgumentException("规则参数无效；数据过期阈值至少为 120 秒且只按时间触发。");
        if(rules.Any(r=>r.Id is "disk_space" or "disk_critical" && r.Threshold>100)||rules.Single(r=>r.Id=="disk_critical").Threshold>rules.Single(r=>r.Id=="disk_space").Threshold)throw new ArgumentException("磁盘阈值为剩余空间百分比（0–100）；严重阈值不能高于警告阈值。");
        using var db = Open(); using var tx = db.BeginTransaction();
        foreach (var rule in rules) Run(db, tx, "UPDATE rules SET config=$json WHERE id=$id", ("$id", rule.Id), ("$json", AlertJson.Write(rule with { Name = defaults.Single(d => d.Id == rule.Id).Name })));
        foreach (var row in Read(db, tx, "SELECT config FROM conditions")) { var condition = AlertJson.Read<AlertCondition>((string)row["config"]!); var reset = condition with { BadCount = 0, GoodCount = 0, FirstBad = condition.IncidentId is null ? null : condition.FirstBad }; Run(db, tx, "UPDATE conditions SET config=$json WHERE key=$key", ("$key", reset.Key), ("$json", AlertJson.Write(reset))); }
        Run(db,tx,"DELETE FROM pending_deadlock_windows");
        Audit(db, tx, actor, "rules_updated", "all"); tx.Commit();
    }
}
