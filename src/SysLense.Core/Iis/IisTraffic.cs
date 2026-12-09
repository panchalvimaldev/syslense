using SysLense.Core.Timeline;

namespace SysLense.Core.Iis;

/// <summary>All sites' request totals for one minute (partial rows of the same minute already summed).</summary>
/// <param name="MinuteUtc">Minute start (UTC).</param>
/// <param name="Count">Requests.</param>
/// <param name="ServerErrors">5xx responses.</param>
/// <param name="TimeSumMs">Sum of time-taken, or null if no site logged it.</param>
/// <param name="TimedCount">Requests that had a time-taken value (divisor for the average).</param>
/// <param name="P95Ms">Highest per-site p95 of the minute (a conservative merge), or null.</param>
public sealed record IisMinuteTotal(DateTime MinuteUtc, long Count, long ServerErrors, double? TimeSumMs, long TimedCount, double? P95Ms);

/// <summary>Timeline series derived from IIS request aggregates.</summary>
/// <param name="RequestsPerSecond">Average req/s per bucket; band = quietest..busiest minute.</param>
/// <param name="ServerErrorsPerMinute">Average 5xx per minute; band = min..max minute.</param>
/// <param name="AvgTimeMs">Request-weighted average time-taken; band = min..max minute average.</param>
/// <param name="P95TimeMs">Request-weighted mean of the minute p95s; band = min..max minute p95.</param>
public sealed record IisTrafficSeries(
    IReadOnlyList<SeriesPoint> RequestsPerSecond,
    IReadOnlyList<SeriesPoint> ServerErrorsPerMinute,
    IReadOnlyList<SeriesPoint> AvgTimeMs,
    IReadOnlyList<SeriesPoint> P95TimeMs);

/// <summary>Turns IIS per-minute totals into timeline series (pure).</summary>
public static class IisTraffic
{
    /// <summary>Bucket origin shared with the metric queries, so IIS and counter lanes line up.</summary>
    public static readonly DateTime BucketOrigin = new(2000, 1, 3, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// Buckets per-minute totals. Minutes without rows count as zero requests (IIS logs every request, so no row
    /// means no traffic), but only inside <paramref name="range"/> and only up to <paramref name="nowUtc"/>.
    /// Buckets with no rows at all are omitted (gaps: no data, e.g. before the agent was installed).
    /// </summary>
    public static IisTrafficSeries Build(IReadOnlyList<IisMinuteTotal> minutes, TimeRange range, TimeSpan bucket, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(minutes);
        if (bucket < TimeSpan.FromMinutes(1))
        {
            throw new ArgumentOutOfRangeException(nameof(bucket), "Buckets are at least one minute.");
        }

        var rps = new List<SeriesPoint>();
        var errors = new List<SeriesPoint>();
        var avg = new List<SeriesPoint>();
        var p95 = new List<SeriesPoint>();
        var end = nowUtc < range.ToUtc ? nowUtc : range.ToUtc;

        foreach (var group in minutes.Where(m => m.MinuteUtc >= range.FromUtc && m.MinuteUtc < range.ToUtc)
                     .GroupBy(m => Floor(m.MinuteUtc, bucket)).OrderBy(g => g.Key))
        {
            var start = group.Key;
            var from = start < range.FromUtc ? range.FromUtc : start;
            var to = start + bucket < end ? start + bucket : end;
            var span = Math.Max(1, (int)Math.Ceiling((to - from).TotalMinutes));
            var rows = group.ToList();
            var full = rows.Count >= span;

            var count = rows.Sum(r => r.Count);
            rps.Add(new SeriesPoint(start, count / 60.0 / span, full ? rows.Min(r => r.Count) / 60.0 : 0, rows.Max(r => r.Count) / 60.0));

            var e = rows.Sum(r => r.ServerErrors);
            errors.Add(new SeriesPoint(start, (double)e / span, full ? rows.Min(r => r.ServerErrors) : 0, rows.Max(r => r.ServerErrors)));

            var timed = rows.Where(r => r.TimeSumMs is not null && r.TimedCount > 0).ToList();
            if (timed.Count > 0)
            {
                var averages = timed.Select(r => r.TimeSumMs!.Value / r.TimedCount).ToList();
                avg.Add(new SeriesPoint(start, timed.Sum(r => r.TimeSumMs!.Value) / timed.Sum(r => r.TimedCount), averages.Min(), averages.Max()));
            }

            var withP95 = rows.Where(r => r.P95Ms is not null && r.Count > 0).ToList();
            if (withP95.Count > 0)
            {
                var weighted = withP95.Sum(r => r.P95Ms!.Value * r.Count) / withP95.Sum(r => r.Count);
                p95.Add(new SeriesPoint(start, weighted, withP95.Min(r => r.P95Ms!.Value), withP95.Max(r => r.P95Ms!.Value)));
            }
        }

        return new IisTrafficSeries(rps, errors, avg, p95);
    }

    /// <summary>Start of the bucket containing <paramref name="utc"/>.</summary>
    public static DateTime Floor(DateTime utc, TimeSpan bucket)
    {
        var ticks = (utc - BucketOrigin).Ticks;
        var floored = ticks - (((ticks % bucket.Ticks) + bucket.Ticks) % bucket.Ticks);
        return BucketOrigin.AddTicks(floored);
    }
}
