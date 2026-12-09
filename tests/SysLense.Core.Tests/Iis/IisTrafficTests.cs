using SysLense.Core.Iis;
using SysLense.Core.Timeline;

namespace SysLense.Core.Tests.Iis;

public class IisTrafficTests
{
    private static readonly DateTime T0 = new(2025, 11, 25, 10, 0, 0, DateTimeKind.Utc);
    private static readonly TimeRange Hour = new(T0, T0.AddHours(1));

    private static IisMinuteTotal M(int minute, long count, long errors = 0, double? sum = null, double? p95 = null) =>
        new(T0.AddMinutes(minute), count, errors, sum, sum is null ? 0 : count, p95);

    [Fact]
    public void OneMinuteBuckets_ConvertToRequestsPerSecond()
    {
        var s = IisTraffic.Build([M(0, 120, 3, 12_000, 400)], Hour, TimeSpan.FromMinutes(1), T0.AddHours(2));

        s.RequestsPerSecond.Should().ContainSingle().Which.Should().Be(new SeriesPoint(T0, 2, 2, 2));
        s.ServerErrorsPerMinute[0].Avg.Should().Be(3);
        s.AvgTimeMs[0].Avg.Should().Be(100);
        s.P95TimeMs[0].Avg.Should().Be(400);
    }

    [Fact]
    public void MissingMinutes_InsideABucket_CountAsZeroTraffic()
    {
        var s = IisTraffic.Build([M(0, 600), M(1, 0), M(5, 300)], Hour, TimeSpan.FromMinutes(10), T0.AddHours(2));

        var p = s.RequestsPerSecond.Single();
        p.Avg.Should().Be(900 / 60.0 / 10);
        p.Min.Should().Be(0);
        p.Max.Should().Be(10);
    }

    [Fact]
    public void TheCurrentBucket_IsAveragedOverElapsedMinutesOnly()
    {
        var s = IisTraffic.Build([M(0, 60), M(1, 60)], Hour, TimeSpan.FromMinutes(10), T0.AddMinutes(2));
        s.RequestsPerSecond.Single().Avg.Should().Be(1);
    }

    [Fact]
    public void TimeAverages_AreRequestWeighted_AndSkipMinutesWithoutTimeTaken()
    {
        var s = IisTraffic.Build([M(0, 100, sum: 10_000, p95: 300), M(1, 300, sum: 90_000, p95: 900), M(2, 50)],
            Hour, TimeSpan.FromMinutes(5), T0.AddHours(2));

        s.AvgTimeMs.Single().Should().Be(new SeriesPoint(T0, 250, 100, 300));
        s.P95TimeMs.Single().Avg.Should().Be((300 * 100 + 900 * 300) / 400.0);
        s.P95TimeMs.Single().Max.Should().Be(900);
    }

    [Fact]
    public void BucketsAlignWithMetricQueries_AndEmptyBucketsAreGaps()
    {
        IisTraffic.Floor(new DateTime(2025, 11, 25, 10, 7, 0, DateTimeKind.Utc), TimeSpan.FromMinutes(5))
            .Should().Be(new DateTime(2025, 11, 25, 10, 5, 0, DateTimeKind.Utc));

        var s = IisTraffic.Build([M(0, 1), M(40, 1)], Hour, TimeSpan.FromMinutes(10), T0.AddHours(2));
        s.RequestsPerSecond.Select(p => p.TimeUtc).Should().Equal(T0, T0.AddMinutes(40));
    }

    [Fact]
    public void SubMinuteBuckets_AreRejected()
    {
        var act = () => IisTraffic.Build([], Hour, TimeSpan.FromSeconds(30), T0);
        act.Should().Throw<ArgumentOutOfRangeException>();
    }
}
