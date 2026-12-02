using System.Net;
using System.Text.Json;
using DBMonitor.Agent;
using DBMonitor.Contracts;
using Microsoft.Extensions.Logging.Abstractions;

if (args.Length is not (3 or 4 or 6)) throw new ArgumentException("Expected data directory, assignment response, result path and optional offline or loopback Receiver mode.");
var realReceiver = args.Length == 6 && args[3] == "receiver";
if (args.Length == 6 && (!realReceiver || !Uri.TryCreate(args[4], UriKind.Absolute, out var address)
    || address.Scheme != "http" || address.Host != "127.0.0.1")) throw new ArgumentException("Only the isolated loopback Receiver is supported.");
var directory = Path.GetFullPath(args[0]);
var response = await File.ReadAllTextAsync(args[1]);
var handler = new FixtureReceiver(response, args.Length == 4 && args[3] == "offline", realReceiver);
using var http = new HttpClient(handler);
if (realReceiver) http.DefaultRequestHeaders.Authorization = new("Bearer", (await File.ReadAllTextAsync(args[5])).Trim());
var options = new AgentOptions
{
    CollectorId = "rollback", ReceiverUrl = realReceiver ? args[4] : "https://receiver.invalid",
    DataDirectory = directory, ManagedConfiguration = true
};
var log = new DiagnosticLog(Path.Combine(directory, "logs"), "agent", "rollback");
var collector = new SqlCollector();
// AgentRunner and Models here are the original, byte-for-byte baseline source.
// SQL execution is always a fixture. HTTP can use fixtures or an isolated real
// loopback Receiver; cache parsing and revision comparison remain unchanged.
var runner = new AgentRunner(options, http, collector, NullLogger<AgentRunner>.Instance,
    log, new EnrollmentClient(options, http, log));
var delivered = await runner.RunOnce(false, CancellationToken.None);
var cached = JsonSerializer.Deserialize<AgentAssignment>(await File.ReadAllTextAsync(Path.Combine(directory, "assignment.json")), Wire.Json)!;
await File.WriteAllTextAsync(args[2], JsonSerializer.Serialize(new
{
    delivered, cached.Revision, targets = cached.Targets.Select(t => t.Id),
    collected = collector.Targets, uploaded = handler.Uploaded,
    engineHeaderSeen = handler.EngineHeaderSeen,
    databaseLogTargets = runner.DatabaseLogTargets().Select(t => t.Id)
}, Wire.Json));

sealed class FixtureReceiver(string assignmentJson, bool offline, bool realReceiver) : DelegatingHandler(new HttpClientHandler())
{
    public List<string> Uploaded { get; } = [];
    public bool EngineHeaderSeen { get; private set; }
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
    {
        EngineHeaderSeen |= request.Headers.Contains("X-DBMonitor-Engines");
        if (offline) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("[]") };
        if (realReceiver)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/batches"))
            {
                var sent = JsonSerializer.Deserialize<SampleBatch>(await request.Content!.ReadAsStringAsync(cancellation), Wire.Json)!;
                Uploaded.AddRange(sent.Targets.Select(t => t.Id));
            }
            return await base.SendAsync(request, cancellation);
        }
        string body = "[]";
        if (request.RequestUri!.AbsolutePath.EndsWith("/config")) body = assignmentJson;
        else if (request.RequestUri.AbsolutePath.EndsWith("/batches"))
        {
            var batch = JsonSerializer.Deserialize<SampleBatch>(await request.Content!.ReadAsStringAsync(cancellation), Wire.Json)!;
            Uploaded.AddRange(batch.Targets.Select(t => t.Id));
            body = JsonSerializer.Serialize(new BatchAcknowledgment(true, batch.BatchId, false, batch.Mode), Wire.Json);
        }
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
    }
}

namespace DBMonitor.Agent
{
    // Offline collector records which targets the real old runner dispatches.
    public sealed class SqlCollector
    {
        public List<string> Targets { get; } = [];
        public void RetainTargets(IEnumerable<SqlTarget> targets) { }
        public Task<TargetSnapshot> Collect(SqlTarget target, CancellationToken cancellation, SamplingIntervals? sampling = null, bool layered = true)
        {
            cancellation.ThrowIfCancellationRequested();
            lock (Targets) Targets.Add(target.Id);
            return Task.FromResult(new TargetSnapshot(target.Id, $"{target.Host}:{target.Port}", target.Kind,
                true, DateTimeOffset.UtcNow, 1, null, [], Sampling: sampling));
        }
    }
}
