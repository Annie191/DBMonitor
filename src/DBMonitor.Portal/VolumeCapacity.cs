using DBMonitor.Contracts;

namespace DBMonitor.Portal;

public sealed record VolumeReading(string Mount,double TotalBytes,double FreeBytes)
{
    public double FreePercent=>100*FreeBytes/TotalBytes;
}
public static class VolumeCapacity
{
    public static (bool Complete,List<VolumeReading> Volumes) Read(TargetSnapshot? target)
    {
        var rows=AlertEngine.Rows(target,"volume_capacity");List<VolumeReading> volumes=[];
        if(target?.Connected!=true||rows is null||rows.Count==0)return(false,volumes);
        var complete=true;
        foreach(var row in rows)
        {
            var mount=AlertEngine.Text(row,"volume_mount_point");var total=AlertEngine.Number(row,"total_bytes");var free=AlertEngine.Number(row,"available_bytes");
            if(string.IsNullOrWhiteSpace(mount)||total is null or <=0||free is null or <0||free>total){complete=false;continue;}
            volumes.Add(new(mount,total.Value,free.Value));
        }
        return(complete,volumes);
    }
    public static (bool? Bad,double? Value,string Detail) Evaluate(TargetSnapshot? target,double threshold)
    {
        var (complete,volumes)=Read(target);var bad=volumes.Where(v=>v.FreePercent<=threshold).ToList();
        var value=volumes.Count>0?volumes.Min(v=>v.FreePercent):(double?)null;
        return(bad.Count>0?true:complete?false:null,value,bad.Count>0?string.Join("；",bad.Select(v=>$"{v.Mount} 剩余 {v.FreeBytes/1073741824:F2} GiB / {v.TotalBytes/1073741824:F2} GiB（{v.FreePercent:F2}%），阈值 ≤ {threshold:F1}%")):(complete?"SQL 文件所在磁盘的剩余空间均高于阈值。":"磁盘容量采样缺失或不完整，无法判断空间是否充足。"));
    }
    public static double? MinimumPercent(TargetSnapshot? target)
    {
        var (complete,volumes)=Read(target);return complete&&volumes.Count>0?volumes.Min(v=>v.FreePercent):null;
    }
}
