using SysLense.Core.Timeline;

namespace SysLense.Core.Toolbox;

/// <summary>Average, busy time (95th percentile), peak and low of a set of per-minute values.</summary>
public sealed record StatSummary(double Avg, double P95, double Peak, double Min, int Minutes)
{
    /// <summary>The summary of the finite values, or null if there are none.</summary>
    public static StatSummary? Of(IEnumerable<double> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var sorted = values.Where(double.IsFinite).Order().ToArray();
        return sorted.Length == 0 ? null : new StatSummary(sorted.Average(), Percentile(sorted, 0.95), sorted[^1], sorted[0], sorted.Length);
    }

    /// <summary>Nearest-rank percentile of already sorted values.</summary>
    public static double Percentile(IReadOnlyList<double> sorted, double p)
    {
        ArgumentNullException.ThrowIfNull(sorted);
        if (sorted.Count == 0)
        {
            throw new ArgumentException("No values.", nameof(sorted));
        }

        var rank = (int)Math.Ceiling(p * sorted.Count);
        return sorted[Math.Clamp(rank - 1, 0, sorted.Count - 1)];
    }

    /// <summary>The same summary with every value transformed (e.g. bytes to GB).</summary>
    public StatSummary Map(Func<double, double> f)
    {
        ArgumentNullException.ThrowIfNull(f);
        return new(f(Avg), f(P95), f(Peak), f(Min), Minutes);
    }
}

/// <summary>A minute of a series and its value.</summary>
public sealed record MinuteValue(DateTime MinuteUtc, double Value);

/// <summary>A run of consecutive bad minutes.</summary>
public sealed record SpikePeriod(DateTime FromUtc, DateTime ToUtc, int Minutes, double Peak, double Avg, DateTime PeakUtc);

/// <summary>A minute where page life expectancy fell sharply.</summary>
public sealed record SpikeDrop(DateTime MinuteUtc, double Before, double After, double DropPct);

/// <summary>
/// Finds the worst minutes and periods of one series (SPEC §5 <c>find_spikes</c>): a ranking, not a correlation
/// engine. A period is a run of minutes at or above the threshold, allowing short gaps.
/// </summary>
public static class SpikeFinder
{
    /// <summary>The <paramref name="top"/> highest minutes, highest first.</summary>
    public static IReadOnlyList<MinuteValue> WorstMinutes(IEnumerable<MinuteValue> series, int top) =>
        [.. series.Where(m => double.IsFinite(m.Value)).OrderByDescending(m => m.Value).ThenBy(m => m.MinuteUtc).Take(top)];

    /// <summary>
    /// Runs of minutes with value ≥ <paramref name="threshold"/>, merged across gaps of up to <paramref name="maxGapMinutes"/>,
    /// ranked by peak × duration.
    /// </summary>
    public static IReadOnlyList<SpikePeriod> WorstPeriods(IEnumerable<MinuteValue> series, double threshold, int top, int maxGapMinutes = 2)
    {
        var periods = new List<SpikePeriod>();
        List<MinuteValue>? run = null;
        foreach (var m in series.Where(m => double.IsFinite(m.Value) && m.Value >= threshold).OrderBy(m => m.MinuteUtc))
        {
            if (run is not null && (m.MinuteUtc - run[^1].MinuteUtc).TotalMinutes > maxGapMinutes + 1)
            {
                periods.Add(ToPeriod(run));
                run = null;
            }

            (run ??= []).Add(m);
        }

        if (run is not null)
        {
            periods.Add(ToPeriod(run));
        }

        return [.. periods.OrderByDescending(p => p.Peak * p.Minutes).ThenBy(p => p.FromUtc).Take(top)];
    }

    /// <summary>
    /// Minutes where the value fell by at least <paramref name="minDropPct"/> % from the highest value of the
    /// previous <paramref name="lookbackMinutes"/> minutes (page life expectancy collapses), largest drops first. Drops
    /// within the same look-back window are reported once, at their lowest point.
    /// </summary>
    public static IReadOnlyList<SpikeDrop> Drops(IEnumerable<MinuteValue> series, double minDropPct, int top, int lookbackMinutes = 30)
    {
        var points = series.Where(m => double.IsFinite(m.Value)).OrderBy(m => m.MinuteUtc).ToList();
        var drops = new List<SpikeDrop>();
        var start = 0;
        for (var i = 1; i < points.Count; i++)
        {
            var from = points[i].MinuteUtc.AddMinutes(-lookbackMinutes);
            while (points[start].MinuteUtc < from)
            {
                start++;
            }

            // At most lookbackMinutes points: linear overall.
            var before = double.NaN;
            for (var j = start; j < i; j++)
            {
                before = double.IsNaN(before) ? points[j].Value : Math.Max(before, points[j].Value);
            }

            if (!(before > 0))
            {
                continue;
            }

            var pct = 100 * (before - points[i].Value) / before;
            if (pct < minDropPct)
            {
                continue;
            }

            var drop = new SpikeDrop(points[i].MinuteUtc, before, points[i].Value, pct);
            if (drops.Count > 0 && (drop.MinuteUtc - drops[^1].MinuteUtc).TotalMinutes <= lookbackMinutes)
            {
                if (drop.After < drops[^1].After)
                {
                    drops[^1] = drop;
                }

                continue;
            }

            drops.Add(drop);
        }

        return [.. drops.OrderByDescending(d => d.DropPct).ThenBy(d => d.MinuteUtc).Take(top)];
    }

    private static SpikePeriod ToPeriod(List<MinuteValue> run)
    {
        var peak = run.MaxBy(m => m.Value)!;
        var to = run[^1].MinuteUtc.AddMinutes(1);
        return new SpikePeriod(run[0].MinuteUtc, to, (int)(to - run[0].MinuteUtc).TotalMinutes, peak.Value, run.Average(m => m.Value), peak.MinuteUtc);
    }
}

/// <summary>A stretch of time with no data.</summary>
public sealed record DataGap(DateTime FromUtc, DateTime ToUtc)
{
    /// <summary>How long the gap lasted.</summary>
    public TimeSpan Duration => ToUtc - FromUtc;
}

/// <summary>Coverage of a window by per-minute data.</summary>
public static class Coverage
{
    /// <summary>Gaps of at least <paramref name="minGap"/> between the minutes that have data, and at the window's edges.</summary>
    public static IReadOnlyList<DataGap> Gaps(IEnumerable<DateTime> minutesWithData, TimeRange window, TimeSpan minGap)
    {
        var gaps = new List<DataGap>();
        var cursor = window.FromUtc;
        foreach (var m in minutesWithData.Where(m => m >= window.FromUtc && m < window.ToUtc).Distinct().Order())
        {
            if (m - cursor >= minGap)
            {
                gaps.Add(new DataGap(cursor, m));
            }

            cursor = m.AddMinutes(1);
        }

        if (window.ToUtc - cursor >= minGap)
        {
            gaps.Add(new DataGap(cursor, window.ToUtc));
        }

        return gaps;
    }
}
