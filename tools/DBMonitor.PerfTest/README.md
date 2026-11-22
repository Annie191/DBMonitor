# DBTEST repeat performance test

Explicit lab workload, never started by the Agent. Reuses the marked 20 GiB table from run `20261025_050127` in DBTEST on EXAMPLE-SQL-01. Uses Windows integrated authentication and encrypted SQL connections under the existing authorized domain identity.

1. Checks source-table ownership/row count, the primary role, FULL recovery, existing full backup, both replicas' storage, memory, log space and AG queues.
2. Creates unique, marked probe and write tables. The original payload is preserved; range updates increment its test Revision column only.
3. Holds a transaction on probe row 3 for 150 seconds with a sleeping blocker and two waiting readers. Separate connections verify SQL error 1222 (3-second lock timeout) and client error -2 (5-second command timeout). Both are distinct from physical disk timeouts.
4. Runs six minutes of two full payload scans, range updates, a bounded 32,768-row insert (258,867,200 payload bytes), SHA-512 calculations and opposite-order probe row locks. SQL uses MAXDOP 1. Counts actual 1205 deadlock errors; rolls back probe transactions.
5. Checkpoints and saves unique compressed/checksummed ordinary log backups, verifies probe rollback and row counts, then observes 150 seconds of cooldown. Retain log backups with the existing backup chain.

Every 15 seconds, guards check 8 GiB disk reserve (including primary system/tempdb and secondary DBTEST volumes), 512 MiB available physical memory, less than 4 GiB used transaction log, healthy AG replicas and queues below 512 MiB. Writers pause above 128 MiB replica queues. An output `STOP` file cancels at the next guard. A 20-minute cancellation deadline and a 22-minute scheduled-task limit bound execution. A failed run still needs its task/session status checked before cleanup.

No instance tuning, global cache flush, database outage, disk detachment, fake alerts or fault-log injection. High CPU, slow I/O or tempdb spills are not guaranteed outcomes. Record the actually observed metrics and distinguish them from the workload intent.

Public-client lab mode accepts `DataSource: "tcp:192.0.2.20,1433"` together with an absolute `SecondaryGuardPath`. Run the executable on the client under a Windows network-only domain logon; passwords stay outside configuration and logs. All workload SQL connects directly to the public endpoint, and a `client_connection` event records the server-observed client, transport, encryption and authentication scheme. This endpoint reaches the node instance and does not prove public Listener failover.

In public mode, the primary's SQL resource and AG guards still run every 15 seconds. A separate authenticated Portal reader atomically refreshes the secondary storage JSON from the real Agent sample. The workload rejects samples older than 180 seconds, future timestamps, the wrong server, missing D: storage, or less than 8 GiB free. The JSON shape is `{"ServerName":"EXAMPLE-SQL-02","ObservedAt":"<UTC timestamp>","Volumes":[{"Name":"D:\\","FreeBytes":24000000000}]}`. Public capacity-fill mode is disabled. Log-backup path existence is checked on SQL Server, not on the client filesystem. The initial preflight also refuses another active performance-workload session.

```json
{"RunId":"20261025_061130","SourceRunId":"20261025_050127","OutputDirectory":"C:\\ProgramData\\DBMonitor-Setup-20261025\\perftest-20261025_061130\\output"}
```

Run `DBMonitor.PerfTest.exe --run config.json` under a full domain logon. Output is unique JSONL plus a final `result.json`; reused output paths and existing table names are rejected. Preserve test data/results for review and remove the completed temporary scheduled task after verifying that no test process or SQL session remains.

`CapacityOnly: true` runs a separate, uniquely named write test: copy exactly 4 GiB of actual payload from the marked source into the new write table in 8,000-row batches, shorten the final payload row, keep replication throttling and capacity guards, back up the log approximately every 512 MiB, verify actual byte/row counts and allow 150 seconds for observation. It does not run the blocking/deadlock mix and does not fill the disk. This mode retains its data for later capacity testing.
