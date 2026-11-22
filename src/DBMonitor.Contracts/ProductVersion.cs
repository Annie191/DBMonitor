namespace DBMonitor.Contracts;

public static class ProductVersion
{
    public static string Current { get; } =
        (System.Reflection.Assembly.GetEntryAssembly()??typeof(ProductVersion).Assembly)
        .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute),false)
        .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion.Split('+')[0]??"unknown";
}
