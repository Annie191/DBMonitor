# DBTEST 20 GiB monitoring validation

Explicit test utility for EXAMPLE-SQL-01 and its DBTEST database. It is never started by the monitoring Agent. Uses encrypted Windows integrated authentication; configuration contains no credentials.

The workload creates two unique tables (`DBMonitor_Payload_<UTC run id>` and `DBMonitor_Deadlock_<UTC run id>`), then inserts **21,474,836,480 actual payload bytes in 2,718,334 rows**. The last row is shorter; compression is disabled. Allocated file size and transaction logs are additional to payload size. It refuses to overwrite existing test objects.

Writes are committed in 8,000-row batches. The FULL recovery mode is retained. Ordinary compressed, checksummed log backups are saved under the SQL instance's existing C: backup directory about every 512 MiB of inserted payload, with unique names. **Retain these `.trn` files with the existing full backup and any other intervening log backups if restoring this backup chain.** The utility neither deletes backup files nor changes the recovery model.

An eight-minute phase runs two payload scans, one small range-update worker, and two dedicated connections that lock the two probe rows in opposite order. A real SQL error 1205 is counted as a deadlock. Probe transactions roll back. SQL work uses MAXDOP 1. There is no disk disconnection, artificial SQL error insertion, global cache flush, or instance memory setting change. A query command timeout (-2) is logged separately and is **not** evidence of a physical disk I/O timeout.

Guards check primary identity, ONLINE/FULL state, at least 8 GiB disk reserve, 512 MiB available physical memory, and less than 4 GiB active transaction log. When DBTEST belongs to an AG, guards also check primary role, replica health, replication queues, and the secondary's data/log volume free space every 15 seconds. An `output-directory/STOP` file cancels the run. The program has a 90-minute deadline, followed by process cleanup through the bounded scheduled task.

The insert loop pauses when redo/send queues exceed 256 MiB and resumes below 128 MiB. For a controlled continuation, use `Resume: true` with the same run ID and a **new** output directory after the previous process and connections have stopped. Both test tables must retain their exact run ownership markers, and the highest ID must match the partition row count. The next insert starts after the actual committed maximum ID; existing rows are not overwritten. Log backup numbering continues after existing uniquely named backups. Final full-scan row/byte verification still applies.

Example nonsecret configuration:

```json
{"RunId":"20261025_050127","OutputDirectory":"C:\\ProgramData\\DBMonitor-Setup-20261025\\dbtest20g\\output2"}
```

Run `DBMonitor.DBTest.exe --run run.json` under the authorized Windows domain identity. A run directory cannot be reused. JSONL records and `result.json` capture progress, actual deadlock victims, unique backup files and final row/byte verification. The tables remain for review; stopping a run does not discard inserted data.
