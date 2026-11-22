using System.Text.Json;

sealed record SecondaryVolume(string Name,long FreeBytes);
sealed record SecondaryStorageSample(string ServerName,DateTimeOffset ObservedAt,SecondaryVolume[] Volumes);

static class SecondaryStorageGuard
{
    public static SecondaryStorageSample Read(string path,DateTimeOffset now)
    {
        var sample=JsonSerializer.Deserialize<SecondaryStorageSample>(File.ReadAllText(path))
            ?? throw new InvalidOperationException("Missing secondary storage sample");
        Validate(sample,now);
        return sample;
    }
    public static void Validate(SecondaryStorageSample sample,DateTimeOffset now)
    {
        if(!string.Equals(sample.ServerName,"EXAMPLE-SQL-02",StringComparison.OrdinalIgnoreCase)
            || now-sample.ObservedAt>TimeSpan.FromSeconds(180)
            || sample.ObservedAt-now>TimeSpan.FromSeconds(5)
            || sample.Volumes is null
            || !sample.Volumes.Any(v=>string.Equals(v.Name,"D:\\",StringComparison.OrdinalIgnoreCase))
            || sample.Volumes.Any(v=>v.FreeBytes<8L*1024*1024*1024))
            throw new InvalidOperationException("Secondary storage sample stale, invalid, or below reserve");
    }
}
