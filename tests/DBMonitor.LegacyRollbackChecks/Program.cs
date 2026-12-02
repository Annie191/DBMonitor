using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DBMonitor.Contracts;
using DBMonitor.Infrastructure;

var checks = 0;
void Check(string name, bool value)
{
    if (!value) throw new Exception(name);
    Console.WriteLine("PASS " + name);
    checks++;
}
var repo = new DirectoryInfo(AppContext.BaseDirectory);
while (repo is not null && !File.Exists(Path.Combine(repo.FullName, "AGENTS.md"))) repo = repo.Parent;
if (repo is null) throw new Exception("Repository root not found.");
var binaryDirectory = new DirectoryInfo(AppContext.BaseDirectory);
var artifactHarness = Path.Combine(binaryDirectory.Parent!.Parent!.FullName,
    "DBMonitor.LegacyAgentHarness", binaryDirectory.Name, "DBMonitor.LegacyAgentHarness.dll");
#if DEBUG
const string configuration = "Debug";
#else
const string configuration = "Release";
#endif
var harness = File.Exists(artifactHarness) ? artifactHarness : Path.Combine(repo.FullName,
    "tests", "DBMonitor.LegacyAgentHarness", "bin", configuration, "net10.0", "DBMonitor.LegacyAgentHarness.dll");
Check("separate legacy Runner executable was built", File.Exists(harness));
var harnessDirectory = Path.GetDirectoryName(harness)!;
var baseline = JsonDocument.Parse(File.ReadAllText(Path.Combine(harnessDirectory, "baseline.json"))).RootElement;
Check("fixture provenance pins the pre-MySQL Agent", baseline.GetProperty("commit").GetString() == "6bbf68eda902e23094ff0dfc8195dc612d1630a4");
foreach (var file in baseline.GetProperty("frozen").EnumerateObject())
{
    var bytes = File.ReadAllBytes(Path.Combine(harnessDirectory, file.Name));
    Check("unchanged historical source: " + file.Name,
        Convert.ToHexStringLower(SHA256.HashData(bytes)) == file.Value.GetProperty("sha256").GetString());
}
foreach (var file in baseline.GetProperty("linked").EnumerateObject())
{
    var bytes = Encoding.UTF8.GetBytes(File.ReadAllText(Path.Combine(repo.FullName, file.Name)).Replace("\r\n", "\n"));
    Check("baseline-identical dependency: " + file.Name,
        Convert.ToHexStringLower(SHA256.HashData(bytes)) == file.Value.GetString());
}

var root = Path.Combine(repo.FullName, ".local", "legacy-rollback-checks", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var control = new ControlStore(Path.Combine(root, "control.db"));
long Revision() => control.Read().Revision;
control.SaveCollector(new("rollback", "Rollback Agent"), Revision(), false, "test");
control.SaveCollector(new("other", "Other Agent"), Revision(), false, "test");
control.RecordEngineCapabilities("rollback", "sqlserver,mysql");
control.SaveTarget(new("sql", "SQL", "Synthetic", "sql.example.invalid", 1433, "master", "instance",
    false, true, ["rollback", "other"], "rollback"), Revision(), "test");
control.SaveTarget(new("mysql", "MySQL", "Synthetic", "mysql.example.invalid", 3306, "information_schema",
    "instance", false, true, ["rollback"], "rollback", "mysql", "fixture"), Revision(), "test");
var mixed = control.Assignment("rollback", ["sqlserver", "mysql"]);
var mixedJson = JsonSerializer.Serialize(mixed, Wire.Json);
var directory = Path.Combine(root, "shared-agent-data");
Directory.CreateDirectory(directory);
var cache = Path.Combine(directory, "assignment.json");
await File.WriteAllTextAsync(cache, mixedJson);
await File.WriteAllTextAsync(Path.Combine(directory, "identity.marker"), "preserved synthetic identity");
await File.WriteAllTextAsync(Path.Combine(directory, "credentials.marker"), "preserved synthetic credential reference");

async Task<JsonElement> RunLegacy(string name, AgentAssignment next, string? dataDirectory = null, bool offline = false)
{
    var responsePath = Path.Combine(root, name + "-response.json");
    var resultPath = Path.Combine(root, name + "-result.json");
    await File.WriteAllTextAsync(responsePath, JsonSerializer.Serialize(next, Wire.Json));
    var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH")
        ?? (Environment.GetEnvironmentVariable("DOTNET_ROOT") is string sdk
            ? Path.Combine(sdk, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet") : "dotnet");
    var launch = new ProcessStartInfo(dotnet) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
    foreach (var argument in new[] { harness, dataDirectory ?? directory, responsePath, resultPath }) launch.ArgumentList.Add(argument);
    if (offline) launch.ArgumentList.Add("offline");
    using var process = Process.Start(launch)!;
    var stdout = process.StandardOutput.ReadToEndAsync();
    var stderr = process.StandardError.ReadToEndAsync();
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    await process.WaitForExitAsync(deadline.Token);
    var output = await stdout; var error = await stderr;
    if (process.ExitCode != 0) throw new Exception("Historical harness failed: " + output + error);
    return JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(resultPath));
}
string[] Ids(JsonElement result, string property) => result.GetProperty(property).EnumerateArray().Select(e => e.GetString()!).Order().ToArray();
var negative = await RunLegacy("same-revision-negative", mixed with { Targets = mixed.Targets.Where(t => t.DatabaseType == "sqlserver").ToList() });
Check("actual old Runner reproduces same-revision stale MySQL collection", Ids(negative, "collected").SequenceEqual(["mysql", "sql"]) && Ids(negative, "targets").Contains("mysql"));
Check("actual old binary sends no engine capability header", !negative.GetProperty("engineHeaderSeen").GetBoolean());
Check("negative control retains the original mixed cache", await File.ReadAllTextAsync(cache) == mixedJson);

var otherBefore = control.Assignment("other", false);
var beforeRollback = Revision();
var capability = control.RecordEngineCapabilities("rollback", null);
var filtered = control.Assignment("rollback", capability.Engines);
Check("SQL-only rollback advances server revision exactly once", filtered.Revision == beforeRollback + 1);
Check("legacy comparison is invalidated by Revision rather than incidental fields", filtered.License == mixed.License && filtered.SamplingVersion == mixed.SamplingVersion && filtered.DatabaseLogVersion == mixed.DatabaseLogVersion);
var spool = Path.Combine(directory, "spool");
Directory.CreateDirectory(spool);
var obsolete = new SampleBatch(1, Guid.NewGuid(), "rollback", "live", DateTimeOffset.UtcNow,
    [new("mysql", "mysql.example.invalid:3306", "instance", true, DateTimeOffset.UtcNow, 1, null, [], DatabaseType: "mysql")]);
var obsoletePath = Path.Combine(spool, "old-mysql.json");
await File.WriteAllTextAsync(obsoletePath, JsonSerializer.Serialize(obsolete, Wire.Json));
var recovered = await RunLegacy("real-server-rollback", filtered);
Check("old Runner adopts the SQL-only assignment in the same data directory", Ids(recovered, "targets").SequenceEqual(["sql"]) && recovered.GetProperty("revision").GetInt64() == filtered.Revision);
Check("old Runner no longer dispatches MySQL", Ids(recovered, "collected").SequenceEqual(["sql"]));
Check("old Runner uploads only SQL Server targets", recovered.GetProperty("delivered").GetBoolean() && Ids(recovered, "uploaded").SequenceEqual(["sql"]));
Check("old database log target list no longer includes MySQL", Ids(recovered, "databaseLogTargets").SequenceEqual(["sql"]));
Check("old Runner removes obsolete MySQL spool after assignment refresh", !File.Exists(obsoletePath));
Check("rollback preserves identity and local credential files", await File.ReadAllTextAsync(Path.Combine(directory, "identity.marker")) == "preserved synthetic identity" && await File.ReadAllTextAsync(Path.Combine(directory, "credentials.marker")) == "preserved synthetic credential reference");
control.RecordEngineCapabilities("rollback", null);
control.RecordEngineCapabilities("rollback", "SQLSERVER,sqlserver,unknown");
Check("repeated legacy configuration and heartbeat declarations do not churn revision", Revision() == filtered.Revision);
var otherAfter = control.Assignment("other", false);
Check("other Agent sees only one revision update with unchanged assignment content", otherAfter.Revision == otherBefore.Revision + 1 && otherAfter.Targets.SequenceEqual(otherBefore.Targets));
control.RecordEngineCapabilities("rollback", "sqlserver,mysql");
var upgraded = control.Assignment("rollback", ["sqlserver", "mysql"]);
await File.WriteAllTextAsync(cache, JsonSerializer.Serialize(upgraded, Wire.Json));
using (var db = control.Open()) ControlStore.Run(db, null, "DELETE FROM collector_engines WHERE collector_id='rollback'");
var beforeFirstReport = Revision();
var firstCapability = control.RecordEngineCapabilities("rollback", null);
Check("first declaration also invalidates a mixed cache from before capability storage", Revision() == beforeFirstReport + 1);
var firstReport = await RunLegacy("first-report-migration", control.Assignment("rollback", firstCapability.Engines));
Check("actual old Runner refreshes cache when the server had no previous capability record", Ids(firstReport, "collected").SequenceEqual(["sql"]));
control.RecordEngineCapabilities("rollback", "sqlserver,mysql");
var beforeRace = Revision();
long AuditCount() { using var db = control.Open(); return Convert.ToInt64(ControlStore.Rows(db, null, "SELECT count(*) count FROM control_audit WHERE action='collector_engines_changed'")[0]["count"]); }
var beforeAudit = AuditCount();
await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => control.RecordEngineCapabilities("rollback", null))));
Check("concurrent equivalent downgrade requests increment revision once", Revision() == beforeRace + 1);
Check("capability change and revision create exactly one audit entry", AuditCount() == beforeAudit + 1);
var offlineDirectory = Path.Combine(root, "offline-old-agent");
Directory.CreateDirectory(offlineDirectory);
await File.WriteAllTextAsync(Path.Combine(offlineDirectory, "assignment.json"), mixedJson);
var offlineResult = await RunLegacy("offline-negative", filtered, offlineDirectory, offline: true);
Check("offline negative control documents unchanged old-binary cache behavior", Ids(offlineResult, "collected").Contains("mysql") && !offlineResult.GetProperty("delivered").GetBoolean());
Console.WriteLine($"{checks} real legacy Runner rollback checks passed");
