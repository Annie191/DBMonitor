using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using DBMonitor.Contracts;
using DBMonitor.Infrastructure;
using DBMonitor.Licensing;
using DBMonitor.Agent;
using Microsoft.Extensions.Logging.Abstractions;

var count = 0;
void Check(string name, bool valid)
{
    if (!valid) throw new Exception(name);
    Console.WriteLine("PASS " + name);
    count++;
}
DirectoryInfo? repo = new DirectoryInfo(AppContext.BaseDirectory);
while (repo is not null && !File.Exists(Path.Combine(repo.FullName, "AGENTS.md"))) repo = repo.Parent;
if (repo is null) throw new Exception("Repository not found.");
var root = Path.Combine(repo.FullName, ".local", "receiver-checks", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
new LicenseStore(Path.Combine(root, "control.db")).Initialize();
var control = new ControlStore(Path.Combine(root, "control.db"));
long Revision() => control.Read().Revision;
var token = control.SaveCollector(new("rollback", "Synthetic rollback"), Revision(), false, "test").Token!;
await File.WriteAllTextAsync(Path.Combine(root, "agent.token"), token);
await File.WriteAllTextAsync(Path.Combine(root, "read.token"), Guid.NewGuid().ToString("N"));
control.RecordEngineCapabilities("rollback", "sqlserver,mysql");
var sql = new ManagedTarget("sql", "SQL", "Synthetic", "sql.example.invalid", 1433, "master", "instance", false, true, ["rollback"], "rollback");
var mysql = sql with { Id = "mysql", Name = "MySQL", Host = "mysql.example.invalid", Port = 3306,
    Database = "information_schema", DatabaseType = "mysql", CredentialRef = "fixture" };
control.SaveTarget(sql, Revision(), "test");
control.SaveTarget(mysql, Revision(), "test");
var databasePath = Path.Combine(root, "batches.db");
await File.WriteAllTextAsync(Path.Combine(root, "receiver.json"), JsonSerializer.Serialize(new
{
    databasePath, readTokenFile = Path.Combine(root, "read.token"), collectors = Array.Empty<object>(),
    controlDatabasePath = Path.Combine(root, "control.db")
}, Wire.Json));
var binaryDirectory = new DirectoryInfo(AppContext.BaseDirectory);
string Binary(string name, string parent)
{
    var artifact = Path.Combine(binaryDirectory.Parent!.Parent!.FullName, name, binaryDirectory.Name, name + ".dll");
#if DEBUG
    const string configuration = "Debug";
#else
    const string configuration = "Release";
#endif
    return File.Exists(artifact) ? artifact : Path.Combine(repo.FullName, parent, name, "bin", configuration, "net10.0", name + ".dll");
}
var receiver = Environment.GetEnvironmentVariable("DBMONITOR_RECEIVER_TEST_BINARY") ?? Binary("DBMonitor.Receiver", "src");
var harness = Binary("DBMonitor.LegacyAgentHarness", "tests");
var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH")
    ?? Path.Combine(Environment.GetEnvironmentVariable("DOTNET_ROOT")!, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
using var reservation = new TcpListener(IPAddress.Loopback, 0);
reservation.Start();
var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
using var tlsReservation = new TcpListener(IPAddress.Loopback, 0);
tlsReservation.Start();
var tlsPort = ((IPEndPoint)tlsReservation.LocalEndpoint).Port;
reservation.Stop();
tlsReservation.Stop();
var url = "http://127.0.0.1:" + port;
var tlsUrl = "https://127.0.0.1:" + tlsPort;
using var certificateKey = RSA.Create(2048);
var certificateRequest = new CertificateRequest("CN=127.0.0.1", certificateKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
var san = new SubjectAlternativeNameBuilder(); san.AddIpAddress(IPAddress.Loopback);
certificateRequest.CertificateExtensions.Add(san.Build());
using var certificate = certificateRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
var pfxPassword = Guid.NewGuid().ToString("N");
var certificatePath = Path.Combine(root, "receiver.pfx");
await File.WriteAllBytesAsync(certificatePath, certificate.Export(X509ContentType.Pfx, pfxPassword));
var start = new ProcessStartInfo(dotnet) { WorkingDirectory = root, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
foreach (var argument in new[] { receiver, "--urls", url + ";" + tlsUrl }) start.ArgumentList.Add(argument);
start.Environment["DBMONITOR_RECEIVER_CONFIG"] = Path.Combine(root, "receiver.json");
start.Environment["ASPNETCORE_Kestrel__Certificates__Default__Path"] = certificatePath;
start.Environment["ASPNETCORE_Kestrel__Certificates__Default__Password"] = pfxPassword;
using var process = Process.Start(start)!;
var stdout = process.StandardOutput.ReadToEndAsync();
var stderr = process.StandardError.ReadToEndAsync();
using var http = new HttpClient { BaseAddress = new Uri(url), Timeout = TimeSpan.FromSeconds(10) };
http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
try
{
    var ready = false;
    for (var attempt = 0; attempt < 80 && !process.HasExited; attempt++)
    {
        try { using var health = await http.GetAsync("/healthz"); ready = health.IsSuccessStatusCode; }
        catch (HttpRequestException) { }
        if (ready) break;
        await Task.Delay(100);
    }
    if (!ready) throw new Exception("Isolated Receiver did not start. See " + root);
    async Task<AgentAssignment> Fetch(string? engines)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/agent/config");
        if (engines is not null) request.Headers.Add("X-DBMonitor-Engines", engines);
        using var response = await http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<AgentAssignment>(Wire.Json))!;
    }
    TargetSnapshot Snapshot(ManagedTarget t) => new(t.Id, $"{t.Host}:{t.Port}", t.Kind, true, DateTimeOffset.UtcNow, 1, null,
        [new("identity", "ok", null, [new() { ["server_name"] = t.Id == "mysql" ? "FORBIDDEN_MYSQL_PAYLOAD" : "SQL" }])], DatabaseType: t.DatabaseType);
    SampleBatch Batch(params TargetSnapshot[] targets) => new(1, Guid.NewGuid(), "rollback", "live", DateTimeOffset.UtcNow, [.. targets]);
    async Task<BatchAcknowledgment> Accept(SampleBatch batch, string? header = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/batches") { Content = JsonContent.Create(batch, options: Wire.Json) };
        if (header is not null) request.Headers.Add("X-DBMonitor-Engines", header);
        using var response = await http.SendAsync(request);
        if (!response.IsSuccessStatusCode) throw new Exception($"Batch returned {(int)response.StatusCode}: " + await response.Content.ReadAsStringAsync());
        var ack = (await response.Content.ReadFromJsonAsync<BatchAcknowledgment>(Wire.Json))!;
        Check("durable ACK matches original batch ID", ack.Acknowledged && ack.BatchId == batch.BatchId);
        return ack;
    }
    SampleBatch Stored(Guid id)
    {
        using var db = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + databasePath); db.Open();
        var row = ControlStore.Rows(db, null, "SELECT payload FROM batches WHERE batch_id=$id", ("$id", id.ToString())).Single();
        return JsonSerializer.Deserialize<SampleBatch>((string)row["payload"]!, Wire.Json)!;
    }
    long Rows(string table, string target)
    {
        using var db = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + databasePath); db.Open();
        return Convert.ToInt64(ControlStore.Rows(db, null, "SELECT COUNT(*) n FROM " + table + " WHERE target_id=$target", ("$target", target))[0]["n"]);
    }
    async Task Reject(SampleBatch batch, string name)
    {
        using var response = await http.PostAsJsonAsync("/api/v1/batches", batch, Wire.Json);
        Check(name, response.StatusCode == HttpStatusCode.Forbidden);
        using var db = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + databasePath); db.Open();
        Check(name + " writes no receipt", ControlStore.Rows(db, null, "SELECT batch_id FROM batches WHERE batch_id=$id", ("$id", batch.BatchId.ToString())).Count == 0);
    }

    var mixedAssignment = await Fetch("sqlserver,mysql");
    Check("new Agent receives both engines", mixedAssignment.Targets.Count == 2);
    var oldAssignment = await Fetch(null);
    Check("fixture license allows the bound instances", oldAssignment.License?.Allowed == true);
    Check("real headerless config request increments revision once", oldAssignment.Revision == mixedAssignment.Revision + 1);
    Check("real old config contains only SQL Server", oldAssignment.Targets.Select(t => t.Id).SequenceEqual(["sql"]));
    Check("repeated headerless config leaves revision stable", (await Fetch(null)).Revision == oldAssignment.Revision);
    var mixed = Batch(Snapshot(sql) with { SourceCollectorId = "forged" }, Snapshot(mysql));
    var ack = await Accept(mixed, "sqlserver,mysql");
    Check("downgraded mixed batch persists SQL Server and discards MySQL", Stored(mixed.BatchId).Targets.Select(t => t.Id).SequenceEqual(["sql"]));
    Check("batch header cannot restore stored MySQL capability", control.EngineCapabilities().Single().Engines.SequenceEqual(["sqlserver"]));
    Check("filtered MySQL never reaches canonical history", Rows("canonical_samples", "mysql") == 0 && Rows("candidate_targets", "mysql") == 0);
    Check("remaining SQL Server source identity is authenticated", Stored(mixed.BatchId).Targets.Single().SourceCollectorId == "rollback");
    Check("SQL Server reaches canonical history", Rows("canonical_samples", "sql") > 0);
    Check("retry has durable duplicate ACK", (await Accept(mixed)).Duplicate && !ack.Duplicate);
    var unsupported = Batch(Snapshot(mysql));
    await Accept(unsupported);
    Check("unsupported-only batch has a durable empty receipt", Stored(unsupported.BatchId).Targets.Count == 0);
    Check("unsupported-only receipt preserves the previous selected SQL sample", Rows("selected_sources", "sql") == 1);
    using (var db = control.Open())
    {
        var diagnostics = ControlStore.Rows(db, null, "SELECT payload FROM diagnostics WHERE code='target_engine_filtered' AND target_id='mysql'")
            .Select(row => JsonSerializer.Deserialize<DiagnosticEvent>((string)row["payload"]!, Wire.Json)!).ToList();
        Check("filtered targets produce explicit diagnostic records", diagnostics.Count > 0);
        Check("persisted filter diagnostics retain engine and authenticated collector", diagnostics.All(e =>
            e.Fields.GetValueOrDefault("databaseType") == "mysql" && e.Fields.GetValueOrDefault("sourceCollector") == "rollback"));
    }
    var mislabeled = Batch(Snapshot(sql), Snapshot(mysql) with { DatabaseType = "sqlserver" });
    await Accept(mislabeled);
    Check("old SQL-only collector cannot poison mixed SQL delivery", Stored(mislabeled.BatchId).Targets.Select(t => t.Id).SequenceEqual(["sql"]));
    await Reject(Batch(Snapshot(sql) with { DatabaseType = "mysql" }), "supported target cannot spoof database type");
    await Reject(Batch(Snapshot(sql), Snapshot(mysql) with { Id = "unbound" }), "unbound target is rejected rather than silently filtered");
    await Reject(Batch(Snapshot(sql), Snapshot(mysql) with { Endpoint = "wrong.invalid:3306" }), "unsupported target still requires bound endpoint");

    var data = Path.Combine(root, "legacy-data"); Directory.CreateDirectory(data);
    await File.WriteAllTextAsync(Path.Combine(data, "assignment.json"), JsonSerializer.Serialize(mixedAssignment, Wire.Json));
    var responsePath = Path.Combine(root, "legacy-response.json");
    await File.WriteAllTextAsync(responsePath, JsonSerializer.Serialize(oldAssignment, Wire.Json));
    var resultPath = Path.Combine(root, "legacy-result.json");
    var legacyStart = new ProcessStartInfo(dotnet) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
    foreach (var arg in new[] { harness, data, responsePath, resultPath, "receiver", url, Path.Combine(root, "agent.token") }) legacyStart.ArgumentList.Add(arg);
    using (var legacy = Process.Start(legacyStart)!)
    {
        var output = legacy.StandardOutput.ReadToEndAsync(); var error = legacy.StandardError.ReadToEndAsync();
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await legacy.WaitForExitAsync(budget.Token); }
        finally { if (!legacy.HasExited) legacy.Kill(entireProcessTree: true); }
        Check("frozen old Runner completes against real Receiver", legacy.ExitCode == 0 && File.Exists(resultPath));
        await output; await error;
    }
    var result = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(resultPath));
    string[] Ids(string property) => result.GetProperty(property).EnumerateArray().Select(v => v.GetString()!).ToArray();
    Check("actual old Runner replaces mixed cached assignment", Ids("targets").SequenceEqual(["sql"]) && result.GetProperty("revision").GetInt64() == oldAssignment.Revision);
    Check("actual old Runner collects and uploads only SQL Server", Ids("collected").SequenceEqual(["sql"]) && Ids("uploaded").SequenceEqual(["sql"]));
    Check("actual old Runner receives successful persistent SQL ACK", result.GetProperty("delivered").GetBoolean() && !result.GetProperty("engineHeaderSeen").GetBoolean());

    bool HasReceipt(Guid id)
    {
        using var db = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + databasePath); db.Open();
        return ControlStore.Rows(db, null, "SELECT batch_id FROM batches WHERE batch_id=$id", ("$id", id.ToString())).Count != 0;
    }
    async Task<(string Directory, string File)> Seed(string name, SampleBatch pending)
    {
        var directory = Path.Combine(root, name); Directory.CreateDirectory(Path.Combine(directory, "spool"));
        await File.WriteAllTextAsync(Path.Combine(directory, "assignment.json"), JsonSerializer.Serialize(mixedAssignment, Wire.Json));
        var file = Path.Combine(directory, "spool", "000-history.json");
        await File.WriteAllTextAsync(file, JsonSerializer.Serialize(pending, Wire.Json));
        return (directory, file);
    }
    async Task<JsonElement> LegacyCycle(string directory, string name)
    {
        var resultFile = Path.Combine(root, name + ".json");
        var launch = new ProcessStartInfo(dotnet) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { harness, directory, responsePath, resultFile, "receiver", url, Path.Combine(root, "agent.token") }) launch.ArgumentList.Add(arg);
        using var child = Process.Start(launch)!;
        var output = child.StandardOutput.ReadToEndAsync(); var error = child.StandardError.ReadToEndAsync();
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await child.WaitForExitAsync(budget.Token); }
        finally { if (!child.HasExited) child.Kill(entireProcessTree: true); }
        await output; await error;
        if (child.ExitCode != 0) throw new Exception("Legacy HTTP cycle failed");
        return JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(resultFile));
    }
    async Task<(bool Delivered, int Collected)> ModernCycle(string directory, bool replayOnly = false)
    {
        var options = new AgentOptions { CollectorId = "rollback", ReceiverUrl = url, DataDirectory = directory, ManagedConfiguration = true };
        var collector = new FixtureCollector();
        var log = new DiagnosticLog(Path.Combine(directory, "logs"), "agent", "rollback", true);
        var runner = new AgentRunner(options, http, collector, NullLogger<AgentRunner>.Instance, log, new EnrollmentClient(options, http, log));
        return (await runner.RunOnce(false, CancellationToken.None, replayOnly), collector.Count);
    }
    var oldPending = Batch(Snapshot(sql), Snapshot(mysql));
    var oldSpool = await Seed("old-raw-mixed-spool", oldPending);
    await LegacyCycle(oldSpool.Directory, "old-raw-result");
    Check("frozen old Runner reproduces whole mixed-Spool deletion before HTTP", !File.Exists(oldSpool.File) && !HasReceipt(oldPending.BatchId));
    var currentPending = Batch(Snapshot(sql), Snapshot(mysql));
    var currentSpool = await Seed("current-mixed-spool", currentPending);
    Check("current Agent replays preexisting mixed Spool after capability downgrade", (await ModernCycle(currentSpool.Directory)).Delivered);
    Check("Receiver stores original history BatchId with SQL Server only", HasReceipt(currentPending.BatchId) && Stored(currentPending.BatchId).Targets.Select(t => t.Id).SequenceEqual(["sql"]));
    var storedHistory = Stored(currentPending.BatchId).Targets.Single();
    var originalHistory = currentPending.Targets.Single(t => t.Id == "sql");
    Check("replayed SQL history retains its original observation and query data", storedHistory.ObservedAt == originalHistory.ObservedAt
        && storedHistory.Endpoint == originalHistory.Endpoint && JsonSerializer.Serialize(storedHistory.Queries, Wire.Json) == JsonSerializer.Serialize(originalHistory.Queries, Wire.Json));
    Check("mixed history removed locally only after matching durable ACK", !File.Exists(currentSpool.File));

    var preparedPending = Batch(Snapshot(sql), Snapshot(mysql));
    var prepared = await Seed("prepared-old-rollback", preparedPending);
    var cliConfig = Path.Combine(root, "prepare-agent.json");
    await File.WriteAllTextAsync(cliConfig, JsonSerializer.Serialize(new AgentOptions
    {
        CollectorId = "rollback", ReceiverUrl = tlsUrl, DataDirectory = prepared.Directory,
        TokenFile = Path.Combine(root, "agent.token"), ManagedConfiguration = true,
        ReceiverCertificateSha256 = certificate.GetCertHashString(HashAlgorithmName.SHA256)
    }, Wire.Json));
    var prepareStart = new ProcessStartInfo(dotnet) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
    foreach (var arg in new[] { Binary("DBMonitor.Agent", "src"), "--config", cliConfig, "--prepare-sqlserver-rollback" }) prepareStart.ArgumentList.Add(arg);
    using (var prepare = Process.Start(prepareStart)!)
    {
        var output = prepare.StandardOutput.ReadToEndAsync(); var error = prepare.StandardError.ReadToEndAsync();
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await prepare.WaitForExitAsync(budget.Token); }
        finally { if (!prepare.HasExited) prepare.Kill(entireProcessTree: true); }
        await File.WriteAllTextAsync(Path.Combine(root, "prepare-stdout.log"), await output);
        await File.WriteAllTextAsync(Path.Combine(root, "prepare-stderr.log"), await error);
        Check("real Agent CLI drains original mixed history over pinned HTTPS", prepare.ExitCode == 0);
    }
    using (var db = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + databasePath))
    {
        db.Open();
        Check("rollback CLI never queries databases or creates a fresh batch", ControlStore.Rows(db, null,
            "SELECT batch_id FROM batches WHERE received_at >= (SELECT received_at FROM batches WHERE batch_id=$id)", ("$id", preparedPending.BatchId.ToString())).Count == 1);
    }
    Check("rollback preparation preserves SQL history under original BatchId", Stored(preparedPending.BatchId).Targets.Select(t => t.Id).SequenceEqual(["sql"]) && !File.Exists(prepared.File));
    var preparedOld = await LegacyCycle(prepared.Directory, "prepared-old-result");
    Check("actual old Runner starts successfully after prepared queue drain", preparedOld.GetProperty("delivered").GetBoolean() && HasReceipt(preparedPending.BatchId));

    control.SaveTarget(sql with { Enabled = false }, Revision(), "test");
    var onlyMySql = Batch(Snapshot(mysql));
    var onlyOld = await Seed("old-zero-targets", onlyMySql);
    await LegacyCycle(onlyOld.Directory, "old-zero-result");
    Check("frozen old Runner reproduces zero-target queue starvation", File.Exists(onlyOld.File) && !HasReceipt(onlyMySql.BatchId));
    var emptyDrain = await ModernCycle(onlyOld.Directory);
    Check("zero-target current Agent replays history without collecting or creating empty live batches", emptyDrain.Delivered && emptyDrain.Collected == 0 && Stored(onlyMySql.BatchId).Targets.Count == 0 && !File.Exists(onlyOld.File));
    control.SaveTarget(sql, Revision(), "test");
    var rejected = Batch(Snapshot(sql) with { Endpoint = "rebound.invalid:1433" });
    var rejectedSpool = await Seed("rejected-drain", rejected);
    var originalBytes = await File.ReadAllBytesAsync(rejectedSpool.File);
    Check("rejected rollback drain reports incomplete and retains original bytes", !(await ModernCycle(rejectedSpool.Directory, true)).Delivered
        && File.ReadAllBytes(rejectedSpool.File).SequenceEqual(originalBytes) && !HasReceipt(rejected.BatchId));

    await Fetch("sqlserver,mysql");
    Check("capability expansion cannot resurrect a previously acknowledged target", (await Accept(unsupported)).Duplicate && Stored(unsupported.BatchId).Targets.Count == 0);
    var modern = Batch(Snapshot(sql), Snapshot(mysql)); await Accept(modern);
    Check("restored capability permits a new MySQL batch", Stored(modern.BatchId).Targets.Count == 2 && Rows("canonical_samples", "mysql") == 1);
    using (var db = control.Open()) ControlStore.Run(db, null, "DELETE FROM collector_engines WHERE collector_id='rollback'");
    var unknown = Batch(Snapshot(sql), Snapshot(mysql)); await Accept(unknown);
    Check("missing stored capability defaults to legacy SQL Server", Stored(unknown.BatchId).Targets.Select(t => t.Id).SequenceEqual(["sql"]));

    async Task<HttpResponseMessage> Events(ManagedTarget target, Guid? id = null)
    {
        var now = DateTimeOffset.UtcNow;
        var batch = new DatabaseEventBatch(1, id ?? Guid.NewGuid(), "rollback", target.Id, $"{target.Host}:{target.Port}",
            new string('a', 64), now, [new(new string('b', 64), "error_log", "synthetic", now, "fixture")], []);
        return await http.PostAsJsonAsync("/api/v1/agent/database-events", batch, Wire.Json);
    }
    await Fetch("sqlserver,mysql");
    using (var denied = await Events(mysql)) Check("MySQL DatabaseEventBatch is forbidden even for dual-engine Agent", denied.StatusCode == HttpStatusCode.Forbidden);
    using (var db = control.Open()) Check("rejected MySQL event creates no event or receipt", ControlStore.Rows(db, null, "SELECT batch FROM database_event_receipts").Count == 0 && ControlStore.Rows(db, null, "SELECT target FROM database_event_targets").Count == 0);
    var eventId = Guid.NewGuid();
    using (var allowed = await Events(sql, eventId)) Check("SQL Server database events remain accepted", allowed.IsSuccessStatusCode);
    using (var duplicate = await Events(sql, eventId)) Check("SQL Server event retry keeps durable duplicate ACK", (await duplicate.Content.ReadFromJsonAsync<BatchAcknowledgment>(Wire.Json))!.Duplicate);
    await Fetch("mysql");
    using (var denied = await Events(sql)) Check("database events require current SQL Server capability", denied.StatusCode == HttpStatusCode.Forbidden);
    control.SaveTarget(sql with { Id = "listener", Kind = "listener" }, Revision(), "test");
    await Fetch(null);
    using (var denied = await Events(sql with { Id = "listener", Kind = "listener" })) Check("Listener cannot submit database events", denied.StatusCode == HttpStatusCode.Forbidden);
    Console.WriteLine($"{count} Receiver checks passed; real loopback HTTP, synthetic databases, no real database connections.");
}

finally
{
    if (!process.HasExited) process.Kill(entireProcessTree: true);
    await process.WaitForExitAsync();
    await File.WriteAllTextAsync(Path.Combine(root, "receiver-stdout.log"), await stdout);
    await File.WriteAllTextAsync(Path.Combine(root, "receiver-stderr.log"), await stderr);
}

sealed class FixtureCollector : IDatabaseCollector
{
    public string DatabaseType => "sqlserver";
    public int Count { get; private set; }
    public void RetainTargets(IEnumerable<SqlTarget> targets) { }
    public Task<TargetSnapshot> Collect(SqlTarget target, CancellationToken cancellation, SamplingIntervals? sampling = null, bool layered = true)
    {
        Count++;
        return Task.FromResult(new TargetSnapshot(target.Id, $"{target.Host}:{target.Port}", target.Kind, true, DateTimeOffset.UtcNow, 1, null, [], DatabaseType: target.DatabaseType));
    }
}
