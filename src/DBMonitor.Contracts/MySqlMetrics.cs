using System.Globalization;

namespace DBMonitor.Contracts;

public static class MySqlMetrics
{
    public static IReadOnlyList<Dictionary<string, object?>>? Rows(TargetSnapshot? target, string name) =>
        target?.Queries.FirstOrDefault(q => q.Name == name && SamplingIntervals.Usable(target, q))?.Rows;

    public static string? Text(Dictionary<string, object?>? row, string field) =>
        row?.GetValueOrDefault(field)?.ToString();

    public static double? Number(Dictionary<string, object?>? row, string field) =>
        double.TryParse(Text(row, field), NumberStyles.Float, CultureInfo.InvariantCulture, out var n)
        && double.IsFinite(n) && n >= 0 ? n : null;

    public static double? Status(TargetSnapshot? target, string field) =>
        target?.Connected == true ? Number(Rows(target, "mysql_status")?.FirstOrDefault(), field) : null;

    public static bool ValidInterval(TargetSnapshot? current, TargetSnapshot? prior)
    {
        if (current?.DatabaseType != "mysql" || prior?.DatabaseType != "mysql"
            || !current.Connected || !prior.Connected || current.Endpoint != prior.Endpoint
            || current.SourceCollectorId != prior.SourceCollectorId)
        {
            return false;
        }

        var seconds = (current.ObservedAt - prior.ObservedAt).TotalSeconds;
        if (seconds is < 10 or > 180)
        {
            return false;
        }

        var uuid = Text(Rows(current, "identity")?.FirstOrDefault(), "server_uuid");
        if (string.IsNullOrWhiteSpace(uuid) || uuid != Text(Rows(prior, "identity")?.FirstOrDefault(), "server_uuid"))
        {
            return false;
        }

        var uptime = Status(current, "Uptime");
        var previous = Status(prior, "Uptime");
        return uptime >= previous && Math.Abs((uptime - previous - seconds) ?? double.PositiveInfinity) <= 5;
    }

    public static double? Rate(TargetSnapshot? current, TargetSnapshot? prior, string field)
    {
        if (!ValidInterval(current, prior))
        {
            return null;
        }

        var a = Status(current, field);
        var b = Status(prior, field);
        return a >= b ? (a - b) / (current!.ObservedAt - prior!.ObservedAt).TotalSeconds : null;
    }

    public static bool? ReplicationThreadBad(TargetSnapshot? target)
    {
        if (target?.Connected != true)
        {
            return null;
        }

        var rows = Rows(target, "mysql_replication");
        if (rows is null)
        {
            return null;
        }

        bool unknown = false;
        foreach (var row in rows)
        {
            var bad = ThreadStateBad(row);
            if (bad == true)
            {
                return true;
            }
            if (bad is null)
            {
                unknown = true;
            }
        }
        return unknown ? null : false;
    }

    public static bool? ReplicationLagBad(TargetSnapshot? target, double threshold)
    {
        if (target?.Connected != true)
        {
            return null;
        }

        var rows = Rows(target, "mysql_replication");
        if (rows is null)
        {
            return null;
        }

        bool unknown = false;
        foreach (var row in rows)
        {
            var delay = ObservedLag(row);
            if (delay is null)
            {
                unknown = true;
            }
            else if (delay > threshold)
            {
                return true;
            }
        }
        return unknown ? null : false;
    }

    public static double? ObservedLag(Dictionary<string, object?> row)
    {
        // A stopped/failed thread cannot supply a trustworthy lag observation,
        // even when the server retains a numeric Seconds_Behind_Source value.
        return ThreadStateBad(row) == false ? Number(row, "Seconds_Behind_Source") : null;
    }

    static bool? ThreadStateBad(Dictionary<string, object?> row)
    {
        var io = Text(row, "Replica_IO_Running");
        var sql = Text(row, "Replica_SQL_Running");
        if (io is not null && io != "Yes" || sql is not null && sql != "Yes"
            || Number(row, "Last_IO_Errno") > 0 || Number(row, "Last_SQL_Errno") > 0)
        {
            return true;
        }
        return io is null || sql is null ? null : false;
    }
}
