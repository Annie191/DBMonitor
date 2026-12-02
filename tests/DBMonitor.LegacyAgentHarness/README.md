# SQL Server-only Agent regression harness

`Legacy/AgentRunner.cs` and `Legacy/Models.cs` are unchanged files from commit
`6bbf68eda902e23094ff0dfc8195dc612d1630a4`, before MySQL integration. They retain
the original revision-only target cache comparison and SQL Server-only models.
`baseline.json` records provenance and SHA256. Other linked production sources
are identical to that baseline, with their hashes checked by the parent suite.

The separate executable deliberately does **not** reference the current Agent
or Contracts assembly. It reads the new assignment JSON using the actual old
models and executes the actual old Runner's cache, dispatch, spool and ACK path.
Only HTTP responses and SQL execution are fixtures; no database is contacted.

Run through `DBMonitor.LegacyRollbackChecks`, which builds this executable,
verifies source hashes and supplies current ControlStore-generated assignments.
This tests the old implementation, not a hand-written imitation of its cache
comparison. It does not claim to validate a historical installer or service.
