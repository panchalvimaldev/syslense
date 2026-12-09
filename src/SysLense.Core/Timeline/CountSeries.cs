namespace SysLense.Core.Timeline;

/// <summary>Turns counts of discrete things (events, log errors) into timeline series (pure).</summary>
public static class CountSeries
{
    /// <summary>Bucket origin shared with the metric queries, so every lane lines up.</summary>
    public static readonly DateTime BucketOrigin = new(2000, 1, 3, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// Rate per hour for each bucket of <paramref name="bucket"/> in [<paramref name="fromUtc"/>, <paramref name="toUtc"/>).
    /// Buckets without counts are zero (the source was being collected, nothing happened), so a burst shows as a
    /// spike rather than a line drawn between distant points. Partial first/last buckets are scaled by their length.
    /// </summary>
    public static IReadOnlyList<SeriesPoint> PerHour(IReadOnlyList<(DateTime TimeUtc, long Count)> counts, DateTime fromUtc, DateTime toUtc, TimeSpan bucket)
    {
        ArgumentNullException.ThrowIfNull(counts);
        if (bucket < TimeSpan.FromMinutes(1))
        {
            throw new ArgumentOutOfRangeException(nameof(bucket), "Buckets are at least one minute.");
        }

        if (toUtc <= fromUtc)
        {
            return [];
        }

        var sums = new Dictionary<DateTime, long>();
        foreach (var (t, n) in counts)
        {
            if (t >= fromUtc && t < toUtc)
            {
                var key = Floor(t, bucket);
                sums[key] = sums.GetValueOrDefault(key) + n;
            }
        }

        var points = new List<SeriesPoint>();
        for (var start = Floor(fromUtc, bucket); start < toUtc; start += bucket)
        {
            var from = start < fromUtc ? fromUtc : start;
            var to = start + bucket < toUtc ? start + bucket : toUtc;
            var hours = Math.Max((to - from).TotalHours, 1.0 / 60);
            var rate = sums.GetValueOrDefault(start) / hours;
            points.Add(new SeriesPoint(start, rate, rate, rate));
        }

        return points;
    }

    /// <summary>Start of the bucket containing <paramref name="timeUtc"/>.</summary>
    public static DateTime Floor(DateTime timeUtc, TimeSpan bucket) =>
        BucketOrigin + TimeSpan.FromTicks((timeUtc - BucketOrigin).Ticks / bucket.Ticks * bucket.Ticks);
}
