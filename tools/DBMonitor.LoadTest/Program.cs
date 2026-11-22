using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

// Explicit, opt-in lab workload. Never run as part of the monitoring Agent.
if (args.Length != 2 || args[0] != "--run")
{ Console.Error.WriteLine("Usage: DBMonitor.LoadTest --run <config.json>"); return 2; }
var config = JsonSerializer.Deserialize<Settings>(File.ReadAllText(args[1]))!;
config.Validate();
Directory.CreateDirectory(config.OutputDirectory);
using var runLock = new FileStream(Path.Combine(config.OutputDirectory, "run.lock"), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
using var log = new StreamWriter(new FileStream(Path.Combine(config.OutputDirectory, "events.jsonl"), FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(15));
var run = new Workload(config, log, deadline);
return await run.Execute();

sealed record Settings(string Server, string ExpectedServer, string Database, string OutputDirectory)
{
    public void Validate()
    {
        if (!Regex.IsMatch(Database, "^DBMonitor_LoadTest_[0-9]{8}_[0-9]{6}$") ||
            !Regex.IsMatch(Server, "^[a-zA-Z0-9.-]+$") || string.IsNullOrWhiteSpace(ExpectedServer) ||
            !Path.IsPathFullyQualified(OutputDirectory)) throw new ArgumentException("Invalid lab configuration.");
    }
}

sealed class Workload(Settings settings, StreamWriter log, CancellationTokenSource deadline)
{
    const long RowLimit = 1_500_000;
    readonly object logGate = new();
    readonly ConcurrentQueue<object> errors = new();
    long reservedRows, insertedRows, insertBatches, scanQueries, pointQueries, updatedRows;
    string phase = "preflight";
    bool created;
    CancellationToken Stop => deadline.Token;
    string ConnectionString(string database) => new SqlConnectionStringBuilder
    {
        DataSource = $"tcp:{settings.Server},1433", InitialCatalog = database,
        IntegratedSecurity = true, Encrypt = SqlConnectionEncryptOption.Mandatory,
        TrustServerCertificate = true, ConnectTimeout = 5, Pooling = false,
        ApplicationName = "DBMonitor.LoadTest/" + settings.Database
    }.ConnectionString;

    void Event(string kind, object? data = null)
    {
        lock (logGate) log.WriteLine(JsonSerializer.Serialize(new { time = DateTimeOffset.UtcNow, phase, kind, data }));
    }
    object Counts() => new { insertedRows = Interlocked.Read(ref insertedRows), insertBatches = Interlocked.Read(ref insertBatches),
        scanQueries = Interlocked.Read(ref scanQueries), pointQueries = Interlocked.Read(ref pointQueries), updatedRows = Interlocked.Read(ref updatedRows) };
    async Task<SqlConnection> Open(string database, CancellationToken token)
    {
        var c = new SqlConnection(ConnectionString(database));
        try { await c.OpenAsync(token); return c; } catch { await c.DisposeAsync(); throw; }
    }
    static async Task<int> Exec(SqlConnection c, string sql, CancellationToken token, int timeout = 20, params (string, object)[] values)
    {
        using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.CommandTimeout = timeout;
        foreach (var (name, value) in values) cmd.Parameters.AddWithValue(name, value);
        return await cmd.ExecuteNonQueryAsync(token);
    }
    static async Task<List<Dictionary<string, object?>>> Rows(SqlConnection c, string sql, CancellationToken token)
    {
        using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.CommandTimeout = 15;
        await using var reader = await cmd.ExecuteReaderAsync(token);
        List<Dictionary<string, object?>> rows = [];
        do { while (await reader.ReadAsync(token)) {
            var row = new Dictionary<string, object?>();
            for (var i = 0; i < reader.FieldCount; i++) row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            rows.Add(row);
        }} while (await reader.NextResultAsync(token));
        return rows;
    }
    static string Lit(string value) => "N'" + value.Replace("'", "''") + "'";
    async Task Guard(SqlConnection c)
    {
        var rows = await Rows(c, "SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ServerName')) server_name; SELECT available_physical_memory_kb available_kb FROM sys.dm_os_sys_memory; SELECT MIN(v.available_bytes) free_bytes FROM sys.master_files f CROSS APPLY sys.dm_os_volume_stats(f.database_id,f.file_id) v; SELECT rs.role_desc FROM sys.dm_hadr_availability_replica_states rs WHERE rs.is_local=1;", Stop);
        if (!string.Equals((string?)rows[0]["server_name"], settings.ExpectedServer, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Physical SQL target changed.");
        if (Convert.ToInt64(rows[1]["available_kb"]) < 2L * 1024 * 1024 || Convert.ToInt64(rows[2]["free_bytes"]) < 10L * 1024 * 1024 * 1024)
            throw new InvalidOperationException("Test stopped: memory or disk reserve reached.");
        if (rows.Skip(3).Any(r => (string?)r["role_desc"] != "PRIMARY")) throw new InvalidOperationException("Target is no longer primary.");
    }
    async Task Observer(CancellationToken token)
    {
        try {
            while (!token.IsCancellationRequested) {
                await using var c = await Open("master", token);
                await Guard(c);
                Event("progress", Counts());
                if (File.Exists(Path.Combine(settings.OutputDirectory, "STOP"))) throw new InvalidOperationException("Operator stop file detected.");
                await Task.Delay(15_000, token);
            }
        } catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { errors.Enqueue(new { observer = true, error = ex.Message }); Event("guard_stop", ex.Message); await deadline.CancelAsync(); }
    }
    async Task Stage(string name, int seconds, params Func<CancellationToken, Task>[] workers)
    {
        phase = name; Event("stage_start", new { seconds, workers = workers.Length, counts = Counts() });
        using var stage = CancellationTokenSource.CreateLinkedTokenSource(Stop);
        stage.CancelAfter(TimeSpan.FromSeconds(seconds));
        async Task Worker(Func<CancellationToken, Task> body)
        {
            try { await body(stage.Token); }
            catch (OperationCanceledException) when (stage.IsCancellationRequested) { }
            catch (SqlException) when (stage.IsCancellationRequested) { }
            catch (Exception ex) { errors.Enqueue(new { phase = name, error = ex.Message }); Event("worker_error", ex.Message); await deadline.CancelAsync(); }
        }
        if (workers.Length == 0) {
            try { await Task.Delay(TimeSpan.FromSeconds(seconds), Stop); }
            catch (OperationCanceledException) when (Stop.IsCancellationRequested) { }
        } else await Task.WhenAll(workers.Select(Worker));
        Event("stage_end", Counts()); Stop.ThrowIfCancellationRequested();
    }
    async Task Prepare()
    {
        phase = "prepare";
        await using var master = await Open("master", Stop); await Guard(master);
        var r = await Rows(master, $"SELECT DB_ID({Lit(settings.Database)}) existing_id,CONVERT(nvarchar(256),SERVERPROPERTY('InstanceDefaultDataPath')) data_path,CONVERT(nvarchar(256),SERVERPROPERTY('InstanceDefaultLogPath')) log_path;", Stop);
        if (r[0]["existing_id"] is not null) throw new InvalidOperationException("Refusing to reuse an existing database.");
        var dataPath = Path.Combine((string)r[0]["data_path"]!, settings.Database + ".mdf");
        var logPath = Path.Combine((string)r[0]["log_path"]!, settings.Database + "_log.ldf");
        await Exec(master, $"CREATE DATABASE [{settings.Database}] ON PRIMARY (NAME={Lit(settings.Database)},FILENAME={Lit(dataPath)},SIZE=128MB,MAXSIZE=1536MB,FILEGROWTH=64MB) LOG ON (NAME={Lit(settings.Database + "_log")},FILENAME={Lit(logPath)},SIZE=128MB,MAXSIZE=512MB,FILEGROWTH=64MB);", Stop, 60);
        created = true; Event("database_created", new { settings.Database, dataMaxMiB = 1536, logMaxMiB = 512, rowLimit = RowLimit });
        await Exec(master, $"ALTER DATABASE [{settings.Database}] SET RECOVERY SIMPLE; ALTER DATABASE [{settings.Database}] SET QUERY_STORE=OFF; ALTER DATABASE [{settings.Database}] SET AUTO_CLOSE OFF;", Stop);
        await using var c = await Open(settings.Database, Stop);
        await Exec(c, """
            EXEC sys.sp_addextendedproperty @name=N'DBMonitor.LoadTest',@value=N'Dedicated bounded monitoring validation; safe to retain for inspection';
            CREATE TABLE dbo.Customers(CustomerId int NOT NULL CONSTRAINT PK_Customers PRIMARY KEY,RegionId int NOT NULL,DisplayName varchar(40) NOT NULL);
            CREATE TABLE dbo.Events(EventId bigint IDENTITY NOT NULL CONSTRAINT PK_Events PRIMARY KEY,CustomerId int NOT NULL,Amount decimal(12,2) NOT NULL,CreatedAt datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(),Payload char(384) NOT NULL);
            CREATE INDEX IX_Events_Customer ON dbo.Events(CustomerId,EventId) INCLUDE(Amount);
            CREATE TABLE dbo.LockProbe(Id int NOT NULL CONSTRAINT PK_LockProbe PRIMARY KEY,Revision int NOT NULL);
            INSERT dbo.LockProbe VALUES(1,0);
            WITH d(n) AS (SELECT n FROM (VALUES(0),(1),(2),(3),(4),(5),(6),(7),(8),(9)) t(n)), nums AS (SELECT 1+a.n+10*b.n+100*c.n+1000*d.n n FROM d a CROSS JOIN d b CROSS JOIN d c CROSS JOIN d)
            INSERT dbo.Customers SELECT n,n%16,CONCAT('Synthetic customer ',n) FROM nums;
            """, Stop);
    }
    async Task Insert(CancellationToken token, int batch, int delay)
    {
        await using var c = await Open(settings.Database, token);
        while (!token.IsCancellationRequested) {
            if (Interlocked.Add(ref reservedRows, batch) > RowLimit) { await Task.Delay(1000, token); continue; }
            var count = await Exec(c, """
                SET XACT_ABORT ON; SET LOCK_TIMEOUT 5000;
                WITH d(n) AS (SELECT n FROM (VALUES(0),(1),(2),(3),(4),(5),(6),(7),(8),(9)) t(n)), nums AS (SELECT TOP (@batch) 1+a.n+10*b.n+100*c.n+1000*d.n n FROM d a CROSS JOIN d b CROSS JOIN d c CROSS JOIN d)
                INSERT dbo.Events(CustomerId,Amount,Payload)
                SELECT ((n+@offset)%10000)+1,CONVERT(decimal(12,2),(n%1000)*1.13),REPLICATE(CHAR(65+n%26),384) FROM nums OPTION(MAXDOP 1);
                """, token, 20, ("@batch", batch), ("@offset", Random.Shared.Next(10000)));
            Interlocked.Add(ref insertedRows, count); Interlocked.Increment(ref insertBatches);
            await Task.Delay(delay, token);
        }
    }
    async Task Scan(CancellationToken token)
    {
        await using var c = await Open(settings.Database, token);
        while (!token.IsCancellationRequested) {
            using var cmd = c.CreateCommand(); cmd.CommandTimeout = 20;
            cmd.CommandText = "SET LOCK_TIMEOUT 5000; SELECT c.RegionId,COUNT_BIG(*) events,SUM(e.Amount) amount,CHECKSUM_AGG(BINARY_CHECKSUM(e.Payload)) payload_checksum FROM dbo.Events e WITH (READUNCOMMITTED,INDEX(PK_Events)) JOIN dbo.Customers c ON c.CustomerId=e.CustomerId GROUP BY c.RegionId OPTION(MAXDOP 1);";
            await using (var reader = await cmd.ExecuteReaderAsync(token)) { while (await reader.ReadAsync(token)) { } }
            Interlocked.Increment(ref scanQueries); await Task.Delay(100, token);
        }
    }
    async Task Lookup(CancellationToken token)
    {
        await using var c = await Open(settings.Database, token);
        while (!token.IsCancellationRequested) {
            var count = await Exec(c, "SET XACT_ABORT ON; SET LOCK_TIMEOUT 5000; SELECT SUM(Amount) FROM dbo.Events WHERE CustomerId=@customer; UPDATE TOP (20) dbo.Events SET Amount=Amount+0.01 WHERE CustomerId=@customer;", token, 20, ("@customer", Random.Shared.Next(1,10001)));
            Interlocked.Add(ref updatedRows, count); Interlocked.Increment(ref pointQueries); await Task.Delay(40, token);
        }
    }
    async Task Blocking()
    {
        phase = "blocking"; Event("stage_start", new { seconds = 85, workers = 2 });
        await using var blocker = await Open(settings.Database, Stop);
        await using var waiter = await Open(settings.Database, Stop);
        // The uncommitted revision is always rolled back on disposal, including cancellation.
        await using var tx = (SqlTransaction)await blocker.BeginTransactionAsync(Stop);
        using (var cmd = blocker.CreateCommand()) {
            cmd.Transaction = tx; cmd.CommandTimeout = 10; cmd.CommandText = "UPDATE dbo.LockProbe SET Revision=Revision+1 WHERE Id=1"; await cmd.ExecuteNonQueryAsync(Stop);
        }
        Event("lock_held", new { blocker = blocker.ServerProcessId, waiter = waiter.ServerProcessId, rollbackAfterSeconds = 80 });
        var pending = Exec(waiter, "SET LOCK_TIMEOUT 85000; SELECT Revision FROM dbo.LockProbe WITH (READCOMMITTEDLOCK) WHERE Id=1;", Stop, 90);
        try { await Task.Delay(80_000, Stop); }
        finally { await tx.RollbackAsync(CancellationToken.None); }
        await pending; Event("lock_released"); await Task.Delay(5_000, Stop); Event("stage_end", Counts());
    }
    public async Task<int> Execute()
    {
        using var observerStop = CancellationTokenSource.CreateLinkedTokenSource(Stop);
        Task? observer = null;
        var success = false;
        try {
            Event("run_start", new { settings.Server, settings.Database, maxMinutes = 15, maxWorkerConnections = 3, maxDopPerQuery = 1, rowLimit = RowLimit });
            await using (var c = await Open("master", Stop)) await Guard(c);
            observer = Observer(observerStop.Token);
            await Stage("baseline", 120);
            await Prepare();
            await Stage("bulk_insert", 180, t => Insert(t, 2000, 750), t => Insert(t, 2000, 750));
            await Stage("aggregation", 150, Scan, Scan);
            await Stage("mixed", 150, t => Insert(t, 1000, 500), Scan, Lookup);
            await Blocking();
            await Stage("cooldown", 120);
            phase = "verify";
            await using var c2 = await Open(settings.Database, Stop);
            var verification = await Rows(c2, """
                SELECT COUNT_BIG(*) event_rows,MIN(EventId) first_id,MAX(EventId) last_id,SUM(CONVERT(bigint,DATALENGTH(Payload))) payload_bytes FROM dbo.Events OPTION(MAXDOP 1);
                SELECT COUNT_BIG(*) customer_rows FROM dbo.Customers;
                SELECT Revision lock_probe_revision FROM dbo.LockProbe WHERE Id=1;
                SELECT name,size*8.0/1024 size_mib,FILEPROPERTY(name,'SpaceUsed')*8.0/1024 used_mib,max_size*8.0/1024 max_mib FROM sys.database_files;
                SELECT s.session_id,s.status,r.blocking_session_id,r.wait_type FROM sys.dm_exec_sessions s LEFT JOIN sys.dm_exec_requests r ON r.session_id=s.session_id WHERE s.program_name LIKE 'DBMonitor.LoadTest/%' AND s.session_id<>@@SPID;
                """, Stop);
            Event("verification", verification); success = true;
        } catch (Exception ex) { errors.Enqueue(new { phase, error = ex.Message }); Event("run_error", new { type = ex.GetType().Name, error = ex.Message }); }
        finally {
            await observerStop.CancelAsync(); if (observer is not null) await observer;
            phase = "finished";
            var result = new { completedAt = DateTimeOffset.UtcNow, success = success && errors.IsEmpty, settings.Server, settings.Database, databaseCreated = created, counts = Counts(), errors = errors.ToArray() };
            File.WriteAllText(Path.Combine(settings.OutputDirectory, "result.json"), JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
            Event("run_end", result);
        }
        return success && errors.IsEmpty ? 0 : 1;
    }
}
