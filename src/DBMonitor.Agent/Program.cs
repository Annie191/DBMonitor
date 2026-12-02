using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using DBMonitor.Agent;
using DBMonitor.Contracts;

if(args.Contains("--version")){Console.WriteLine(ProductVersion.Current);return 0;}
if(args.Contains("--store-mysql-credential"))return MySqlCredentialCommand.Run(args);
string? configPath = Environment.GetEnvironmentVariable("DBMONITOR_AGENT_CONFIG");
for (var i = 0; i < args.Length - 1; i++) if (args[i] == "--config") configPath = args[i + 1];
configPath ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "DBMonitor", "Agent", "agent.json");
try
{
    var options = JsonSerializer.Deserialize<AgentOptions>(File.ReadAllText(configPath), Wire.Json) ?? throw new ArgumentException("Empty agent configuration.");
    options.Validate();
    var prepareRollback = args.Contains("--prepare-sqlserver-rollback");
    if(prepareRollback && (!options.ManagedConfiguration || args.Contains("--once") || args.Contains("--self-test")))
        throw new ArgumentException("Rollback preparation requires managed configuration and a dedicated invocation.");
    var token = File.ReadAllText(options.TokenFile).Trim();
    if (token.Length < 32 || token.Any(char.IsWhiteSpace)) throw new ArgumentException("Invalid collector token file.");
    if (args.Contains("--validate-config")) { Console.WriteLine("Configuration valid. SQL and receiver connectivity have not been tested."); return 0; }
    var handler = new HttpClientHandler();
    if (options.ReceiverCertificateSha256 is { } pin)
    {
        handler.ServerCertificateCustomValidationCallback = (_, certificate, _, errors) =>
            certificate is not null &&
            (errors & (SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateNotAvailable)) == 0 &&
            DateTime.UtcNow >= certificate.NotBefore.ToUniversalTime() && DateTime.UtcNow <= certificate.NotAfter.ToUniversalTime() &&
            CryptographicOperations.FixedTimeEquals(certificate.GetCertHash(HashAlgorithmName.SHA256), Convert.FromHexString(pin));
    }
    using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
    http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    http.DefaultRequestHeaders.Add("X-DBMonitor-Engines",prepareRollback?"sqlserver":"sqlserver,mysql");
    var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { ContentRootPath = AppContext.BaseDirectory });
    builder.Services.AddWindowsService(service => service.ServiceName = "DBMonitor.Agent");
    if (OperatingSystem.IsWindows())
        builder.Logging.AddFilter<Microsoft.Extensions.Logging.EventLog.EventLogLoggerProvider>(level => level >= LogLevel.Information);
    builder.Services.AddSingleton(options);
    builder.Services.AddSingleton(http);
    builder.Services.AddSingleton(new DiagnosticLog(Path.Combine(options.DataDirectory,"logs"),"agent",options.CollectorId,true));
    builder.Services.AddSingleton<SqlCollector>();
    builder.Services.AddSingleton<IMySqlCredentialStore>(new DpapiMySqlCredentialStore(Path.Combine(options.DataDirectory,"credentials")));
    builder.Services.AddSingleton<IMySqlQuerySessionFactory,MySqlQuerySessionFactory>();
    builder.Services.AddSingleton<MySqlCollector>();
    builder.Services.AddSingleton<IDatabaseCollector,DatabaseCollector>();
    builder.Services.AddSingleton<EnrollmentClient>();
    builder.Services.AddSingleton<AgentRunner>();
    if (prepareRollback || args.Contains("--once") || args.Contains("--self-test"))
    {
        using var host = builder.Build();
        var delivered = await host.Services.GetRequiredService<AgentRunner>().RunOnce(args.Contains("--self-test"), CancellationToken.None, replayOnly:prepareRollback);
        if(prepareRollback) Console.WriteLine(delivered?"Historical queue drained. Keep the Agent stopped before replacing its binary.":"Historical queue remains or upload is paused. Preserve the data directory and do not downgrade yet; retry after resolving connectivity or rejection.");
        return delivered ? 0 : 2;
    }
    builder.Services.AddHostedService<Worker>();
    builder.Services.AddHostedService<DatabaseLogWorker>();
    await builder.Build().RunAsync();
    return 0;
}
catch (Exception exception)
{
    // Do not print credentials, connection strings or raw query exceptions.
    Console.Error.WriteLine($"Agent startup failed ({exception.GetType().Name}). Check configuration, paths, permissions and service identity.");
    return 1;
}
