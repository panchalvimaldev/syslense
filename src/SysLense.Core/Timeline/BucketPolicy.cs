namespace SysLense.Core.Timeline;

/// <summary>Chooses an aggregation bucket so a chart over a time range has at most a given number of points.</summary>
public static class BucketPolicy
{
    /// <summary>Allowed bucket sizes. The smallest is the storage resolution (one minute).</summary>
    public static IReadOnlyList<TimeSpan> Sizes { get; } =
    [
        TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10),
        TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30), TimeSpan.FromHours(1), TimeSpan.FromHours(2),
        TimeSpan.FromHours(3), TimeSpan.FromHours(6), TimeSpan.FromHours(12), TimeSpan.FromDays(1),
    ];

    /// <summary>Smallest allowed bucket with at most <paramref name="maxPoints"/> buckets in <paramref name="range"/>.</summary>
    public static TimeSpan Choose(TimeRange range, int maxPoints)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPoints, 1);
        foreach (var size in Sizes)
        {
            if (range.Duration / size <= maxPoints)
            {
                return size;
            }
        }

        return Sizes[^1];
    }
}
