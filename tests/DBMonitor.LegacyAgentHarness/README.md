# SQL Server-only Agent regression harness

`Legacy/AgentRunner.cs`, `Legacy/Models.cs` and `Legacy/Diagnostics.cs` are unchanged files from commit
`6bbf68eda902e23094ff0dfc8195dc612d1630a4`, before MySQL integration. They retain
the original revision-only target cache comparison and SQL Server-only models.
`baseline.json` records provenance and SHA256. Other linked production sources
are identical to that baseline, with their hashes checked by the parent suite.
Diagnostics is now frozen separately so the current field whitelist can evolve
without changing the historical Runner's dependency behavior or provenance.

The separate executable deliberately does **not** reference the current Agent
or Contracts assembly. It reads the new assignment JSON using the actual old
models and executes the actual old Runner's cache, dispatch, spool and ACK path.
SQL execution is always a fixture; no database is contacted. By default HTTP
responses are fixtures as well. The Receiver suite can instead connect the
unchanged Runner to a real isolated Receiver on `http://127.0.0.1` using the
optional `receiver <loopback-url> <token-file>` arguments. The token is read from
an ignored local file and never passed as a command-line value.

Run through `DBMonitor.LegacyRollbackChecks`, which builds this executable,
verifies source hashes and supplies current ControlStore-generated assignments.
This tests the old implementation, not a hand-written imitation of its cache
comparison. It does not claim to validate a historical installer or service.

`DBMonitor.ReceiverChecks` additionally verifies that the real old Runner fetches
a changed Revision, replaces a mixed cached Assignment and receives a persistent
SQL Server batch ACK over HTTP. No frozen source file is modified.

The raw mixed-Spool and zero-target scenarios are explicit negative controls:
the original Runner deletes a mixed historical file before upload, or never
replays history when its Assignment is empty. Receiver fixes cannot change that
binary. The supported rollback path first runs the current Agent's
`--prepare-sqlserver-rollback` against the same stopped data directory; real HTTPS
tests confirm its original historical BatchId is committed before the old
Runner starts. Raw mixed queues must never be handed directly to that old binary.
