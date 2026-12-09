namespace SysLense.Core.Timeline;

/// <summary>One aggregated point of a time series: start of its bucket plus avg/min/max.</summary>
/// <param name="TimeUtc">Bucket start, UTC.</param>
/// <param name="Avg">Average over the bucket.</param>
/// <param name="Min">Minimum over the bucket.</param>
/// <param name="Max">Maximum over the bucket.</param>
public sealed record SeriesPoint(DateTime TimeUtc, double Avg, double Min, double Max)
{
    /// <summary>Applies <paramref name="f"/> to all values. If <paramref name="f"/> is decreasing, min and max swap.</summary>
    public SeriesPoint Map(Func<double, double> f)
    {
        var a = f(Min);
        var b = f(Max);
        return new SeriesPoint(TimeUtc, f(Avg), Math.Min(a, b), Math.Max(a, b));
    }
}

/// <summary>Helpers for series values derived from raw metrics.</summary>
public static class Derived
{
    /// <summary>Percent of physical memory in use, from available bytes and total physical bytes.</summary>
    public static double MemoryUsedPercent(double availableBytes, double totalPhysicalBytes) =>
        totalPhysicalBytes <= 0 ? double.NaN : Math.Clamp(100.0 * (1 - (availableBytes / totalPhysicalBytes)), 0, 100);

    /// <summary>Bytes per second to megabits per second.</summary>
    public static double BytesPerSecondToMbps(double bytesPerSecond) => bytesPerSecond * 8 / 1_000_000;
}
