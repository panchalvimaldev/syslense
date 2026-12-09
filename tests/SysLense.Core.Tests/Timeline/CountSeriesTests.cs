using SysLense.Core.Timeline;

namespace SysLense.Core.Tests.Timeline;

public class CountSeriesTests
{
    private static readonly DateTime T0 = new(2025, 11, 25, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Counts_BecomeAZeroFilledRatePerHour()
    {
        var counts = new List<(DateTime, long)> { (T0.AddMinutes(5), 2), (T0.AddMinutes(20), 1), (T0.AddMinutes(70), 3) };

        var points = CountSeries.PerHour(counts, T0, T0.AddHours(3), TimeSpan.FromMinutes(30));

        points.Select(p => p.TimeUtc).Should().Equal(Enumerable.Range(0, 6).Select(i => T0.AddMinutes(30 * i)));
        points.Select(p => p.Avg).Should().Equal(6, 0, 6, 0, 0, 0);
        points.Should().OnlyContain(p => p.Min == p.Avg && p.Max == p.Avg);
    }

    [Fact]
    public void PartialBuckets_AreScaledByTheirLength_AndCountsOutsideTheRangeIgnored()
    {
        var counts = new List<(DateTime, long)> { (T0.AddMinutes(-1), 100), (T0.AddMinutes(50), 1), (T0.AddMinutes(75), 1) };

        var points = CountSeries.PerHour(counts, T0.AddMinutes(45), T0.AddMinutes(90), TimeSpan.FromHours(1));

        points.Should().HaveCount(2);
        points[0].Should().Be(new SeriesPoint(T0, 4, 4, 4), "one in the 15 minutes of the first bucket that are in range");
        points[1].Should().Be(new SeriesPoint(T0.AddHours(1), 2, 2, 2), "one in 30 minutes");
    }

    [Fact]
    public void Buckets_LineUpWithTheSharedOrigin()
    {
        CountSeries.Floor(T0.AddMinutes(17), TimeSpan.FromMinutes(5)).Should().Be(T0.AddMinutes(15));
        CountSeries.Floor(T0.AddMinutes(17), TimeSpan.FromDays(1)).Should().Be(T0.Date);
    }

    [Fact]
    public void EmptyRanges_AndTinyBuckets()
    {
        CountSeries.PerHour([], T0, T0, TimeSpan.FromMinutes(5)).Should().BeEmpty();
        var act = () => CountSeries.PerHour([], T0, T0.AddHours(1), TimeSpan.FromSeconds(30));
        act.Should().Throw<ArgumentOutOfRangeException>();
    }
}
