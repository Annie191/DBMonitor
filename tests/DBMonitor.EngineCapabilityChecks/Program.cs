using System.Text.Json;
using DBMonitor.Contracts;
using DBMonitor.Infrastructure;

var count = 0;
void Check(string name, bool valid)
{
    if (!valid) throw new Exception(name);
    Console.WriteLine("PASS " + name);
    count++;
}
void Reject(string name, Action action)
{
    try { action(); }
    catch (ArgumentException) { Check(name, true); return; }
    throw new Exception("Expected rejection: " + name);
}
var root = Path.Combine(Path.GetTempPath(), "dbmonitor-engines-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var path = Path.Combine(root, "control.db");
var store = new ControlStore(path);
long Revision() => store.Read().Revision;
store.SaveCollector(new("legacy", "Legacy"), Revision(), false, "test");
store.SaveCollector(new("modern", "Modern"), Revision(), false, "test");
store.SaveCollector(new("unknown", "Unknown"), Revision(), false, "test");
var mysql = new ManagedTarget("mysql", "MySQL", "Synthetic", "db.example.invalid", 3306,
    "information_schema", "instance", false, true, ["modern"], "modern", "mysql", "synthetic");
var sql = mysql with { Id = "sql", DatabaseType = "sqlserver", Port = 1433, Database = "master", CredentialRef = null, Collectors = ["legacy"], PreferredCollector = "legacy" };
Check("no invented capability before Agent request", store.EngineCapabilities().Count == 0);
store.SaveTarget(sql, Revision(), "test");
Check("unreported legacy Agent still accepts SQL Server configuration", store.Assignment("legacy", false).Targets.Single().Id == "sql");
Reject("unreported Agent cannot activate MySQL", () => store.SaveTarget(mysql, Revision(), "test"));
store.SaveTarget(mysql with { Enabled = false }, Revision(), "test");
Check("initial demo can retain an inactive target before first declaration", !store.Read().Targets.Single(t => t.Id == "mysql").Enabled);
Check("inactive bootstrap target is never assigned", store.Assignment("modern", true).Targets.Count == 0);
var revision = Revision();
var legacy = store.RecordEngineCapabilities("legacy", null);
Check("missing engine header records legacy SQL Server support", legacy.Engines.SequenceEqual(["sqlserver"]));
Check("first registered capability report invalidates unknown legacy caches", Revision() == revision + 1);
revision = Revision();
store.RecordEngineCapabilities("legacy", "SQLSERVER,sqlserver");
Check("equivalent legacy capability report does not increment revision", Revision() == revision);
Reject("legacy Agent cannot activate MySQL", () => store.SaveTarget(mysql with { Collectors = ["legacy"], PreferredCollector = "legacy" }, Revision(), "test"));
Check("rejected binding does not activate target or change revision", Revision() == revision && !store.Read().Targets.Single(t => t.Id == "mysql").Enabled);
var modern = store.RecordEngineCapabilities("modern", " MYSQL, sqlserver,mysql,oracle ");
Check("known engine names are normalized and deduplicated", modern.Engines.SequenceEqual(["sqlserver", "mysql"]));
store.SaveTarget(mysql, Revision(), "test");
Check("capable Agent can activate MySQL", store.Assignment("modern", modern.Engines).Targets.Single().Id == "mysql");
var beforeEquivalent = Revision();
store.RecordEngineCapabilities("modern", "mysql,SQLSERVER, mysql,unknown");
Check("set order casing and duplicate names do not increment revision", Revision() == beforeEquivalent);
Check("capabilities survive process/store reopen", new ControlStore(path).EngineCapabilities().Single(c => c.CollectorId == "modern").Engines.Contains("mysql"));
Reject("every backup collector must support MySQL", () => store.SaveTarget(mysql with { Collectors = ["modern", "legacy"] }, Revision(), "test"));
Reject("unknown backup collector cannot bypass preferred collector validation", () => store.SaveTarget(mysql with { Collectors = ["modern", "unknown"] }, Revision(), "test"));
var beforeDowngrade = Revision();
store.RecordEngineCapabilities("modern", "sqlserver");
Check("latest downgrade replaces previous MySQL capability", !store.EngineCapabilities().Single(c => c.CollectorId == "modern").Engines.Contains("mysql"));
Check("downgraded assignment filters MySQL and advances revision once", store.Assignment("modern", ["sqlserver"]).Targets.Count == 0 && Revision() == beforeDowngrade + 1);
Reject("downgraded Agent blocks MySQL configuration edits", () => store.SaveTarget(mysql with { Name = "Edited" }, Revision(), "test"));
store.SaveTarget(mysql with { Enabled = false }, Revision(), "test");
Check("unsupported existing MySQL target can still be disabled", !store.Read().Targets.Single(t => t.Id == "mysql").Enabled);
Reject("reactivation checks capability again", () => store.SaveTarget(mysql, Revision(), "test"));
store.SaveTarget(sql with { Name = "Still manageable" }, Revision(), "test");
Check("MySQL downgrade does not block SQL Server administration", store.Read().Targets.Single(t => t.Id == "sql").Name == "Still manageable");
store.RecordEngineCapabilities("modern", "sqlserver,mysql");
store.SaveTarget(mysql, Revision(), "test");
Check("upgrade restores MySQL assignment", store.Assignment("modern", ["sqlserver", "mysql"]).Targets.Count == 1);
Check("unknown advertised names cannot grant an engine", ControlStore.ParseEngineDeclaration("oracle,postgres").Length == 0);
Check("explicit engine lists do not silently grant SQL Server", ControlStore.ParseEngineDeclaration("mysql").SequenceEqual(["mysql"]));
Reject("oversized engine declaration rejected", () => store.RecordEngineCapabilities("modern", new string('x', 513)));
Reject("unregistered collector cannot create capability record", () => store.RecordEngineCapabilities("missing", "mysql"));
var code = JsonSerializer.SerializeToElement(store.CreateEnrollmentCode("Synthetic", 24, 2, "test"));
var join = "Bearer " + code.GetProperty("code").GetString();
store.RegisterEnrollment(join, new("pending-old", "OLD", "1.1.0", new string('a', 64)), "127.0.0.1");
var beforePending = Revision();
store.RecordEngineCapabilities("pending-old", null);
Check("pending registration capability does not invalidate fleet assignments", Revision() == beforePending);
var beforeApproval = Revision();
Reject("approval cannot bind legacy Agent to MySQL", () => store.ApproveEnrollment("pending-old", new("Old", "Synthetic", 60, ["mysql"], Revision()), "test"));
Check("failed approval preserves registration and revision", Revision() == beforeApproval && store.Authenticate("Bearer " + new string('a', 64)) is null);
store.ApproveEnrollment("pending-old", new("Old", "Synthetic", 60, ["sql"], Revision()), "test");
Check("legacy approval can still bind SQL Server", store.Assignment("pending-old", false).Targets.Single().Id == "sql");
store.RegisterEnrollment(join, new("pending-new", "NEW", "test", new string('b', 64)), "127.0.0.1");
store.RecordEngineCapabilities("pending-new", "sqlserver,mysql");
store.RecordEngineCapabilities("modern", "sqlserver");
var beforeInvalidApproval = JsonSerializer.Serialize(store.Read(), Wire.Json);
Reject("approval validates existing downgraded MySQL collectors as well as new Agent", () =>
    store.ApproveEnrollment("pending-new", new("New", "Synthetic", 60, ["sql", "mysql"], Revision()), "test"));
Check("invalid final binding rolls back all targets collector registration and revision",
    JsonSerializer.Serialize(store.Read(), Wire.Json) == beforeInvalidApproval);
Check("rejected final binding leaves new Agent pending and unauthenticated",
    store.GetEnrollmentStatus("pending-new", "Bearer " + new string('b', 64))?.Status == "pending"
    && store.Authenticate("Bearer " + new string('b', 64)) is null);
using (var db = store.Open())
{
    Check("invalid final binding does not write approval audit",
        ControlStore.Rows(db, null, "SELECT id FROM control_audit WHERE action='enrollment_approved' AND subject='pending-new'").Count == 0);
    ControlStore.Run(db, null, "DELETE FROM collector_engines WHERE collector_id='modern'");
}
Reject("approval also rejects unconfirmed existing MySQL collector", () =>
    store.ApproveEnrollment("pending-new", new("New", "Synthetic", 60, ["mysql"], Revision()), "test"));
store.RecordEngineCapabilities("modern", "sqlserver,mysql");
store.ApproveEnrollment("pending-new", new("New", "Synthetic", 60, ["mysql"], Revision()), "test");
Check("capable pending Agent can be approved with MySQL", store.Assignment("pending-new", true).Targets.Single().Id == "mysql");
store.RecordEngineCapabilities("unknown", "sqlserver,mysql");
store.DeleteCollector("unknown", Revision(), "unknown", "test");
Check("collector deletion removes capability telemetry", !store.EngineCapabilities().Any(c => c.CollectorId == "unknown"));
Reject("retired collector cannot resurrect capability telemetry", () => store.RecordEngineCapabilities("unknown", "mysql"));
Check("capability output does not contain credentials or tokens", !JsonSerializer.Serialize(store.EngineCapabilities()).Contains(new string('b', 64)));
Console.WriteLine($"{count} engine capability checks passed");
