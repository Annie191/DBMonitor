using System.Text.Json;

namespace DBMonitor.LicenseIssuer;

public sealed class IssuerFileException(string operation, string path, string message, Exception? inner = null) : Exception(message, inner)
{
    public string Operation { get; } = operation;
    public string FilePath { get; } = path;
}

public static class IssuerFiles
{
    public static string SavePath(string destination)
    {
        if (string.IsNullOrWhiteSpace(destination)) throw new ArgumentException("请选择保存位置和文件名。");
        var path = Path.GetFullPath(destination);
        var parent = Path.GetDirectoryName(path)!;
        if (!Directory.Exists(parent)) throw new IssuerFileException("check_output_directory", parent, $"保存目录不存在或当前无法访问：\n{parent}\n\n请重新选择一个存在且可写的本地文件夹；如使用移动盘或网络共享，请先确认已连接。");
        if (Directory.Exists(path)) throw new IssuerFileException("check_output_file", path, $"选择的位置是文件夹，请填写完整文件名：\n{path}");
        if (File.Exists(path)) throw new IssuerFileException("check_output_file", path, $"文件已经存在，请选择新的文件名：\n{path}");
        return path;
    }

    public static T At<T>(string operation, string path, string title, Func<T> action)
    {
        try { return action(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            var advice = error switch {
                DirectoryNotFoundException => "目录不存在或连接已断开，请确认上述路径可以访问。",
                FileNotFoundException => "文件不存在，请确认文件位置。",
                UnauthorizedAccessException => "当前 Windows 账号没有访问权限，或选中的是文件夹。",
                _ => "文件可能正被占用、磁盘空间不足或设备不可用，请检查后重试。"
            };
            throw new IssuerFileException(operation, path, $"{title}：\n{path}\n\n{advice}", error);
        }
    }

    public static void At(string operation, string path, string title, Action action) => At(operation, path, title, () => { action(); return true; });

    public static string InitialDirectory()
    {
        foreach (var folder in new[] { Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), AppContext.BaseDirectory, Path.GetTempPath() })
            if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder)) return folder;
        return Path.GetPathRoot(AppContext.BaseDirectory)!;
    }

    public static string? LogError(string directory, string action, Exception error)
    {
        var problem = error as IssuerFileException;
        // Record paths and stack frames only; exception messages may contain user input.
        var record = JsonSerializer.Serialize(new { timeUtc = DateTimeOffset.UtcNow, action, operation = problem?.Operation, path = problem?.FilePath, errorType = (error.InnerException ?? error).GetType().Name, stack = (error.InnerException ?? error).StackTrace });
        foreach (var folder in new[] { Path.Combine(directory, "logs"), Path.Combine(Path.GetTempPath(), "DBMonitorLicenseIssuer", "logs") })
        {
            try {
                Directory.CreateDirectory(folder);
                var path = Path.Combine(folder, "issuer-" + DateTime.UtcNow.ToString("yyyyMMdd") + ".jsonl");
                File.AppendAllText(path, record + "\n"); return path;
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return null;
    }
}
