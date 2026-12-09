using System.Globalization;
using System.Text;
using SysLense.Core.Timeline;

namespace SysLense.Server.Components.Charts;

/// <summary>
/// Pure SVG geometry for the server-rendered charts. Plots use a fixed viewBox width and stretch horizontally
/// (<c>preserveAspectRatio="none"</c> with non-scaling strokes); all labels are HTML positioned in percent.
/// </summary>
internal static class ChartGeometry
{
    /// <summary>ViewBox width of every plot.</summary>
    public const double Width = 1000;

    /// <summary>Points further apart than this many buckets are not connected (missing data is shown as a gap).</summary>
    public const double GapBuckets = 2.5;

    /// <summary>SVG path for the average line, broken at gaps.</summary>
    public static string LinePath(IReadOnlyList<SeriesPoint> points, TimeRange range, TimeSpan bucket, double yMax, double height)
    {
        var sb = new StringBuilder();
        foreach (var segment in Segments(points, bucket))
        {
            for (var i = 0; i < segment.Count; i++)
            {
                var p = segment[i];
                sb.Append(i == 0 ? 'M' : 'L').Append(F(X(p, range, bucket))).Append(' ').Append(F(Y(p.Avg, yMax, height))).Append(' ');
            }

            if (segment.Count == 1)
            {
                // A lone point: draw a short horizontal tick so it is visible.
                sb.Append("h2 ");
            }
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>SVG path for the min–max band (one closed polygon per contiguous segment).</summary>
    public static string BandPath(IReadOnlyList<SeriesPoint> points, TimeRange range, TimeSpan bucket, double yMax, double height)
    {
        var sb = new StringBuilder();
        foreach (var segment in Segments(points, bucket))
        {
            if (segment.Count < 2)
            {
                continue;
            }

            for (var i = 0; i < segment.Count; i++)
            {
                var p = segment[i];
                sb.Append(i == 0 ? 'M' : 'L').Append(F(X(p, range, bucket))).Append(' ').Append(F(Y(p.Max, yMax, height))).Append(' ');
            }

            for (var i = segment.Count - 1; i >= 0; i--)
            {
                var p = segment[i];
                sb.Append('L').Append(F(X(p, range, bucket))).Append(' ').Append(F(Y(p.Min, yMax, height))).Append(' ');
            }

            sb.Append("Z ");
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>The point whose bucket contains <paramref name="timeUtc"/>, or null.</summary>
    public static SeriesPoint? At(IReadOnlyList<SeriesPoint> points, DateTime timeUtc, TimeSpan bucket)
    {
        // Points are sorted by time; binary search for the last bucket start <= time.
        int lo = 0, hi = points.Count - 1, found = -1;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            if (points[mid].TimeUtc <= timeUtc)
            {
                found = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return found >= 0 && timeUtc < points[found].TimeUtc + bucket ? points[found] : null;
    }

    /// <summary>Y coordinate (0 at top) for a value on an axis from 0 to <paramref name="yMax"/>; slightly over-range values are clipped.</summary>
    public static double Y(double value, double yMax, double height) =>
        height - (Math.Clamp(yMax <= 0 ? 0 : value / yMax, 0, 1.02) * height);

    /// <summary>Percentage (0..100) across a range, for positioning HTML labels.</summary>
    public static string Percent(DateTime timeUtc, TimeRange range) => F(Math.Clamp(range.FractionOf(timeUtc), 0, 1) * 100);

    /// <summary>Invariant number formatting with up to two decimals.</summary>
    public static string F(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    private static double X(SeriesPoint p, TimeRange range, TimeSpan bucket) =>
        range.FractionOf(p.TimeUtc + (bucket / 2)) * Width;

    private static IEnumerable<List<SeriesPoint>> Segments(IReadOnlyList<SeriesPoint> points, TimeSpan bucket)
    {
        var current = new List<SeriesPoint>();
        SeriesPoint? previous = null;
        foreach (var p in points)
        {
            if (!double.IsFinite(p.Avg) || !double.IsFinite(p.Min) || !double.IsFinite(p.Max))
            {
                continue;
            }

            if (previous is not null && p.TimeUtc - previous.TimeUtc > bucket * GapBuckets && current.Count > 0)
            {
                yield return current;
                current = [];
            }

            current.Add(p);
            previous = p;
        }

        if (current.Count > 0)
        {
            yield return current;
        }
    }
}
