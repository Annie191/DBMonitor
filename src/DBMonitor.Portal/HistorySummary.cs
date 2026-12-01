using System.Text.Json.Serialization;

namespace DBMonitor.Portal;

public sealed record HistoryPoint(DateTimeOffset Time, bool Connected, double? BatchRate, double? ReadLatency,
    double? WriteLatency, double? IoMiB, double? Deadlocks, double? PendingIoMs, double? DiskFreePercent,
    double? MemoryMiB, double? Connections, DateTimeOffset? IntervalStart,
    [property: JsonIgnore] int ExpectedIntervalSeconds,double? Qps=null,double? UptimeSeconds=null,double? ThreadsRunning=null);

public sealed record PeriodMetric(double? Value, bool Partial, int ValidCount, int MissingCount,
    DateTimeOffset? From, DateTimeOffset? To, double? CoverageSeconds = null, DateTimeOffset? PeakAt = null);

public sealed record HistorySummary(PeriodMetric Deadlocks, PeriodMetric PendingIoMs)
{
    public static HistorySummary Create(IReadOnlyList<HistoryPoint> points, DateTimeOffset start, DateTimeOffset end, bool truncated)
    {
        // Never apportion a counter delta across the left boundary: its event times are unknown.
        var intervals = points.Where(p => p.IntervalStart >= start).ToList();
        var counts = intervals.Where(p => Valid(p.Deadlocks)).ToList();
        var io = points.Where(p => Valid(p.PendingIoMs)).ToList();
        var missingCounts = intervals.Count - counts.Count;
        var missingIo = points.Count - io.Count;
        var coverage = counts.Sum(p => (p.Time - p.IntervalStart!.Value).TotalSeconds);
        var firstInterval = counts.FirstOrDefault();
        var lastInterval = counts.LastOrDefault();
        var firstIo = io.FirstOrDefault();
        var lastIo = io.LastOrDefault();
        var peak = io.MaxBy(p => p.PendingIoMs);
        bool EdgesMissing(HistoryPoint? first, HistoryPoint? last, DateTimeOffset? from) =>
            first is null || last is null || from is null ||
            (from.Value - start).TotalSeconds > Tolerance(first) ||
            (end - last.Time).TotalSeconds > Tolerance(last);
        // Counters can bridge a missed poll if ValidInterval accepts the delta. A gauge cannot.
        var ioGaps = points.Zip(points.Skip(1)).Any(pair =>
            (pair.Second.Time - pair.First.Time).TotalSeconds > Math.Max(Tolerance(pair.First), Tolerance(pair.Second)));
        return new(
            new(counts.Count == 0 ? null : counts.Sum(p => p.Deadlocks!.Value),
                truncated || missingCounts > 0 || EdgesMissing(firstInterval, lastInterval, firstInterval?.IntervalStart),
                counts.Count, missingCounts, firstInterval?.IntervalStart, lastInterval?.Time, coverage),
            new(peak?.PendingIoMs,
                truncated || missingIo > 0 || ioGaps || EdgesMissing(firstIo, lastIo, firstIo?.Time),
                io.Count, missingIo, firstIo?.Time, lastIo?.Time, PeakAt: peak?.Time));
    }

    private static bool Valid(double? value) => value is >= 0 && double.IsFinite(value.Value);
    private static int Tolerance(HistoryPoint point) => Math.Clamp(point.ExpectedIntervalSeconds * 2, 30, 180);
}
