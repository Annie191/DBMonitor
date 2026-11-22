using DBMonitor.Licensing;
using DBMonitor.LicenseIssuer;

internal static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        var store = new IssuerKeyStore();
        if (args.Length > 0)
        {
            try
            {
                string Arg(string name) { var i = Array.IndexOf(args, name); if (i < 0 || i + 1 == args.Length) throw new ArgumentException("缺少参数 " + name); return args[i + 1]; }
                if (args.Contains("--initialize-key")) { store.Create(); File.WriteAllText(Arg("--public-out"), LicenseFormat.Write(store.Public())); return 0; }
                if (args.Contains("--render-preview")) { ApplicationConfiguration.Initialize(); using var form=new IssuerForm(store){StartPosition=FormStartPosition.Manual,Location=new(-30000,-30000),ShowInTaskbar=false}; form.Show();Application.DoEvents();using var bitmap=new Bitmap(form.Width,form.Height);form.DrawToBitmap(bitmap,new Rectangle(Point.Empty,bitmap.Size));bitmap.Save(Arg("--output"));form.Close();return 0; }
                if (args.Contains("--sign"))
                {
                    var request = LicenseFormat.Read<ActivationRequest>(File.ReadAllText(Arg("--request")));
                    store.Issue(request, Arg("--customer"), "subscription", DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.Parse(Arg("--expires")).ToUniversalTime(), null, int.Parse(Arg("--instances")), Arg("--out")); return 0;
                }
                throw new ArgumentException("不支持的命令。");
            }
            catch (Exception e) {
                var log = IssuerFiles.LogError(store.DirectoryPath, args[0], e);
                if (Array.IndexOf(args, "--error-out") is var at && at >= 0 && at + 1 < args.Length) {
                    try { File.WriteAllText(args[at + 1], (e is LicenseException or ArgumentException or IssuerFileException or IOException ? e.Message : e.GetType().Name) + "\n诊断日志：" + log); }
                    catch (Exception writeError) when (writeError is IOException or UnauthorizedAccessException) { }
                }
                return 1;
            }
        }
        ApplicationConfiguration.Initialize(); Application.Run(new IssuerForm(store)); return 0;
    }
}
