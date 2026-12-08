using SysLense.Agent.Collection;

namespace SysLense.Agent.Tests.Collection;

public class MinuteAggregatorTests
{
    private static readonly DateTime T0 = new(2025, 11, 25, 10, 29, 0, DateTimeKind.Utc);

    [Fact]
    public void FlushCompleted_ComputesAvgMinMaxPerMinute()
    {
        var agg = new MinuteAggregator();
        agg.Add("cpu", null, T0.AddSeconds(5), 10);
        agg.Add("cpu", null, T0.AddSeconds(10), 70);
        agg.Add("cpu", null, T0.AddSeconds(55), 40);

        var points = agg.FlushCompleted(T0.AddMinutes(1).AddSeconds(1));

        points.Should().ContainSingle();
        var p = points[0];
        p.MinuteUtc.Should().Be(T0);
        p.MinuteUtc.Kind.Should().Be(DateTimeKind.Utc);
        p.Avg.Should().Be(40);
        p.Min.Should().Be(10);
        p.Max.Should().Be(70);
        p.Samples.Should().Be(3);
        p.Sum.Should().BeNull();
    }

    [Fact]
    public void FlushCompleted_KeepsTheCurrentMinuteOpen()
    {
        var agg = new MinuteAggregator();
        agg.Add("cpu", null, T0.AddSeconds(5), 10);
        agg.Add("cpu", null, T0.AddMinutes(1).AddSeconds(5), 20);

        var points = agg.FlushCompleted(T0.AddMinutes(1).AddSeconds(6));

        points.Should().ContainSingle().Which.MinuteUtc.Should().Be(T0);
        agg.OpenBuckets.Should().Be(1);
        agg.FlushAll().Should().ContainSingle().Which.Avg.Should().Be(20);
        agg.OpenBuckets.Should().Be(0);
    }

    [Fact]
    public void Instances_AreAggregatedSeparately_AndOrderedDeterministically()
    {
        var agg = new MinuteAggregator();
        agg.Add("disk", "1 D:", T0, 5);
        agg.Add("disk", "0 C:", T0, 1);
        agg.Add("disk", "_Total", T0, 6);
        agg.Add("cpu", null, T0, 50);

        var points = agg.FlushAll();

        points.Select(p => (p.Metric, p.Instance)).Should().Equal(
            ("cpu", null), ("disk", "0 C:"), ("disk", "1 D:"), ("disk", "_Total"));
    }

    [Fact]
    public void Amounts_AreSummedExactly()
    {
        var agg = new MinuteAggregator();
        agg.Add("net", "eth0", T0.AddSeconds(5), 200, amount: 1000);
        agg.Add("net", "eth0", T0.AddSeconds(10), 100, amount: 500);

        agg.FlushAll().Single().Sum.Should().Be(1500);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void NonFiniteValues_AreIgnored(double value)
    {
        var agg = new MinuteAggregator();
        agg.Add("cpu", null, T0, value);
        agg.Add("cpu", null, T0, 5, amount: value);

        agg.OpenBuckets.Should().Be(0);
    }

    [Fact]
    public void FloorToMinute_TruncatesAndReturnsUtc()
    {
        var t = new DateTime(2025, 1, 1, 13, 45, 59, 999, DateTimeKind.Utc);
        MinuteAggregator.FloorToMinute(t).Should().Be(new DateTime(2025, 1, 1, 13, 45, 0, DateTimeKind.Utc));
    }
}
