using DBMonitor.MySqlDemo;

var root = Path.GetFullPath(Path.Combine(".local", "probe-cleanup-checks", Guid.NewGuid().ToString("N")));
Directory.CreateDirectory(root);
var passed = 0;
void Check(string name, bool valid)
{
    if (!valid) throw new Exception(name);
    Console.WriteLine("PASS " + name); passed++;
}
string successful;
using (var probe = new LiveProbeWorkspace(root))
{
    successful = probe.DirectoryPath;
    Directory.CreateDirectory(Path.Combine(successful, "spool"));
    File.WriteAllText(Path.Combine(successful, "spool", "fixture.json"), "fixture");
    probe.Complete();
}
Check("successful probe removes its own cache, spool and logs", !Directory.Exists(successful));
string failed;
using (var probe = new LiveProbeWorkspace(root)) failed = probe.DirectoryPath;
Check("failed probe evidence is retained", Directory.Exists(failed));
Check("recent failed probe remains within seven-day retention", LiveProbeWorkspace.Cleanup(root) == 0 && Directory.Exists(failed));
Check("expired inactive failed probe is removed", LiveProbeWorkspace.Cleanup(root, DateTimeOffset.UtcNow.AddDays(8)) == 1 && !Directory.Exists(failed));
using (var active = new LiveProbeWorkspace(root))
{
    Check("active probe lease prevents cleanup beyond cutoff", LiveProbeWorkspace.Cleanup(root, DateTimeOffset.UtcNow.AddDays(8)) == 0 && Directory.Exists(active.DirectoryPath));
    active.Complete();
}
var unmarked = Path.Combine(root, Guid.NewGuid().ToString("N")); Directory.CreateDirectory(unmarked);
File.WriteAllText(Path.Combine(unmarked, "keep.txt"), "unowned evidence");
var named = Path.Combine(root, "unrelated"); Directory.CreateDirectory(named);
LiveProbeWorkspace.Cleanup(root, DateTimeOffset.UtcNow.AddDays(8));
Check("unmarked and unrelated directories are preserved", File.Exists(Path.Combine(unmarked, "keep.txt")) && Directory.Exists(named));
string malformed;
using (var probe = new LiveProbeWorkspace(root)) malformed = probe.DirectoryPath;
File.WriteAllText(Path.Combine(malformed, ".dbmonitor-probe.json"), "{");
Check("malformed marker is preserved for inspection", LiveProbeWorkspace.Cleanup(root, DateTimeOffset.UtcNow.AddDays(8)) == 0 && Directory.Exists(malformed));
Console.WriteLine($"{passed} Demo probe cleanup checks passed; isolated filesystem only.");
