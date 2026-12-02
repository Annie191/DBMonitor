using System.Text.Json;

namespace DBMonitor.MySqlDemo;

// Only marked, inactive GUID directories created by this helper are eligible
// for deletion. Older unmarked probe evidence is deliberately left untouched.
public sealed class LiveProbeWorkspace : IDisposable
{
    const string Marker = ".dbmonitor-probe.json";
    const string Owner = "DBMonitor.MySqlDemo.check-live";
    readonly string root;
    readonly Guid id;
    readonly FileStream lease;
    bool success, disposed;
    public string DirectoryPath { get; }

    public LiveProbeWorkspace(string directory)
    {
        root = Path.GetFullPath(directory);
        EnsureNoLinkedAncestors(root);
        Directory.CreateDirectory(root);
        Cleanup(root);
        id = Guid.NewGuid();
        DirectoryPath = Path.Combine(root, id.ToString("N"));
        Directory.CreateDirectory(DirectoryPath);
        lease = new FileStream(Path.Combine(DirectoryPath, ".probe.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try { WriteState("running"); }
        catch { lease.Dispose(); throw; }
    }

    public void Complete() => success = true;

    void WriteState(string status) => File.WriteAllText(Path.Combine(DirectoryPath, Marker),
        JsonSerializer.Serialize(new ProbeState(Owner, id, DateTimeOffset.UtcNow, status)));

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { WriteState(success ? "success" : "failed"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        finally { lease.Dispose(); }
        if (success)
            try { DeleteOwned(root, DirectoryPath); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public static int Cleanup(string directory, DateTimeOffset? utcNow = null)
    {
        var root = Path.GetFullPath(directory);
        EnsureNoLinkedAncestors(root);
        if (!Directory.Exists(root)) return 0;
        var now = utcNow ?? DateTimeOffset.UtcNow;
        var removed = 0;
        foreach (var path in Directory.EnumerateDirectories(root))
        {
            if (!Guid.TryParseExact(Path.GetFileName(path), "N", out var id)) continue;
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) continue;
                var marker = new FileInfo(Path.Combine(path, Marker));
                if (!marker.Exists || marker.Length > 4096) continue;
                var state = JsonSerializer.Deserialize<ProbeState>(File.ReadAllText(marker.FullName));
                if (state is null || state.Owner != Owner || state.Id != id || state.UpdatedAt > now.AddDays(-7)) continue;
                // A running check may legitimately outlive the retention cutoff.
                using (new FileStream(Path.Combine(path, ".probe.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) { }
                DeleteOwned(root, path);
                removed++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        }
        return removed;
    }

    static void EnsureNoLinkedAncestors(string path)
    {
        for (DirectoryInfo? current = new(path); current is not null; current = current.Parent)
            if (current.Exists && (current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Probe cleanup cannot use linked directories.");
    }

    static void DeleteOwned(string root, string directory)
    {
        var resolved = Path.GetFullPath(directory);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!resolved.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, comparison)
            || !Guid.TryParseExact(Path.GetFileName(resolved), "N", out _)) throw new IOException("Unsafe probe cleanup path.");
        EnsureNoLinkedAncestors(resolved);
        var pending = new Stack<string>(); pending.Push(resolved);
        while (pending.TryPop(out var current))
            foreach (var entry in Directory.EnumerateFileSystemEntries(current))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked probe content is preserved.");
                if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
            }
        // All absolute targets were checked to remain inside the probe root.
        Directory.Delete(resolved, recursive: true);
    }

    sealed record ProbeState(string Owner, Guid Id, DateTimeOffset UpdatedAt, string Status);
}
