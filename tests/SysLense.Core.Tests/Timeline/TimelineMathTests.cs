using SysLense.Core.Timeline;

namespace SysLense.Core.Tests.Timeline;

public class TimeRangeTests
{
    private static readonly DateTime Now = new(2025, 11, 25, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Constructor_RejectsEmptyOrReversedRanges()
    {
        var act = () => new TimeRange(Now, Now);
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Last_EndsNow()
    {
        var r = TimeRange.Last(TimeSpan.FromHours(6), Now);
        r.ToUtc.Should().Be(Now);
        r.Duration.Should().Be(TimeSpan.FromHours(6));
    }

    [Fact]
    public void Zoom_SelectsTheFractionRange_InEitherDragDirection()
    {
        var r = TimeRange.Last(TimeSpan.FromHours(10), Now);
        var zoomed = r.Zoom(0.8, 0.2);
        zoomed.FromUtc.Should().Be(r.FromUtc.AddHours(2));
        zoomed.ToUtc.Should().Be(r.FromUtc.AddHours(8));
    }

    [Fact]
    public void Zoom_NeverGoesBelowFiveMinutes_AndStaysCentred()
    {
        var r = TimeRange.Last(TimeSpan.FromHours(1), Now);
        var zoomed = r.Zoom(0.5, 0.501);
        zoomed.Duration.Should().Be(TimeRange.MinimumDuration);
        (zoomed.FromUtc + (zoomed.Duration / 2)).Should().BeCloseTo(r.TimeAt(0.5005), TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void ZoomOut_DoublesAroundTheMiddle_ButNotIntoTheFuture()
    {
        var past = new TimeRange(Now.AddHours(-10), Now.AddHours(-8));
        var wider = past.ZoomOut(2, Now);
        wider.FromUtc.Should().Be(Now.AddHours(-11));
        wider.ToUtc.Should().Be(Now.AddHours(-7));

        var recent = TimeRange.Last(TimeSpan.FromHours(1), Now).ZoomOut(2, Now);
        recent.ToUtc.Should().Be(Now);
        recent.Duration.Should().Be(TimeSpan.FromHours(2));
    }

    [Fact]
    public void Shift_MovesByAFraction_AndClampsAtNow()
    {
        var r = new TimeRange(Now.AddHours(-4), Now.AddHours(-2));
        r.Shift(-0.5, Now).FromUtc.Should().Be(Now.AddHours(-5));
        var later = r.Shift(5, Now);
        later.ToUtc.Should().Be(Now);
        later.Duration.Should().Be(TimeSpan.FromHours(2));
    }

    [Fact]
    public void FractionOf_AndTimeAt_AreInverse()
    {
        var r = TimeRange.Last(TimeSpan.FromHours(4), Now);
        r.FractionOf(r.TimeAt(0.25)).Should().BeApproximately(0.25, 1e-9);
    }
}

public class BucketPolicyTests
{
    private static readonly DateTime Now = new(2025, 11, 25, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(1, 1)]        // 1 h → per-minute
    [InlineData(6, 1)]        // 6 h = 360 minutes ≤ 480
    [InlineData(24, 5)]       // 1440 min: 2 min → 720 > 480, 5 min → 288
    [InlineData(24 * 7, 30)]  // 7 d: 15 min → 672, 30 min → 336
    [InlineData(24 * 30, 2)]  // 30 d (in hours below): 2 h → 360
    public void Choose_PicksTheSmallestBucketWithinTheLimit(int hours, int expected)
    {
        var bucket = BucketPolicy.Choose(TimeRange.Last(TimeSpan.FromHours(hours), Now), 480);
        var expectedSpan = hours == 24 * 30 ? TimeSpan.FromHours(expected) : TimeSpan.FromMinutes(expected);
        bucket.Should().Be(expectedSpan);
    }

    [Fact]
    public void Choose_FallsBackToOneDay_ForHugeRanges() =>
        BucketPolicy.Choose(TimeRange.Last(TimeSpan.FromDays(5000), Now), 10).Should().Be(TimeSpan.FromDays(1));
}

public class AxisScaleTests
{
    [Theory]
    [InlineData(0, 0, 1, 0.25)]
    [InlineData(37, 100, 100, 25)]     // percentages keep a 0-100 axis
    [InlineData(130, 100, 150, 50)]    // but grow when the data exceeds it
    [InlineData(3.2, 0, 4, 1)]
    [InlineData(0.07, 0, 0.08, 0.02)]
    [InlineData(double.NaN, 10, 10, 2.5)]
    public void Nice_ChoosesRoundStepsCoveringTheData(double dataMax, double floor, double expectedMax, double expectedStep)
    {
        var axis = AxisScale.Nice(dataMax, 4, floor);
        axis.Max.Should().BeApproximately(expectedMax, 1e-9);
        axis.Step.Should().BeApproximately(expectedStep, 1e-9);
        axis.Max.Should().BeGreaterThanOrEqualTo(double.IsFinite(dataMax) ? dataMax : 0);
    }

    [Fact]
    public void Ticks_RunFromZeroToMax() =>
        new AxisScale(100, 25).Ticks.Should().Equal(0, 25, 50, 75, 100);
}

public class TimeTicksTests
{
    [Fact]
    public void Generate_AlignsToRoundLocalTimes()
    {
        var range = new TimeRange(new DateTime(2025, 11, 25, 9, 7, 0, DateTimeKind.Utc), new DateTime(2025, 11, 25, 15, 7, 0, DateTimeKind.Utc));
        var ticks = TimeTicks.Generate(range, TimeZoneInfo.Utc);
        ticks.Select(t => t.Label).Should().Equal("10:00", "11:00", "12:00", "13:00", "14:00", "15:00");
        ticks.Should().OnlyContain(t => t.TimeUtc >= range.FromUtc && t.TimeUtc < range.ToUtc);
    }

    [Fact]
    public void Generate_UsesTheDisplayZone_ForHalfHourOffsets()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("Test+0530", TimeSpan.FromMinutes(330), "Test", "Test");
        var range = new TimeRange(new DateTime(2025, 11, 25, 0, 0, 0, DateTimeKind.Utc), new DateTime(2025, 11, 25, 3, 0, 0, DateTimeKind.Utc));
        var ticks = TimeTicks.Generate(range, zone);
        ticks[0].Label.Should().Be("05:30");
        ticks[0].TimeUtc.Should().Be(range.FromUtc);
    }

    [Fact]
    public void Generate_ShowsDates_ForLongRanges()
    {
        var range = new TimeRange(new DateTime(2025, 11, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2025, 11, 8, 0, 0, 0, DateTimeKind.Utc));
        var ticks = TimeTicks.Generate(range, TimeZoneInfo.Utc);
        ticks.Count.Should().BeInRange(2, 8);
        ticks[0].Label.Should().Be("01 Nov");
    }
}

public class SeriesPointTests
{
    [Fact]
    public void Map_SwapsMinAndMax_ForDecreasingTransforms()
    {
        // Available memory 2..6 GB of 8 GB → used 25%..75%: the min of the input becomes the max of the output.
        var p = new SeriesPoint(DateTime.UnixEpoch, 4, 2, 6).Map(v => Derived.MemoryUsedPercent(v, 8));
        p.Avg.Should().Be(50);
        p.Min.Should().Be(25);
        p.Max.Should().Be(75);
    }

    [Fact]
    public void BytesPerSecondToMbps_UsesDecimalMegabits() =>
        Derived.BytesPerSecondToMbps(125_000).Should().Be(1);
}
