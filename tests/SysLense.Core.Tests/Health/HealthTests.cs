using SysLense.Core.Formatting;
using SysLense.Core.Health;

namespace SysLense.Core.Tests.Health;

public class AgentStateEvaluatorTests
{
    private static readonly DateTime Now = new(2025, 11, 25, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(2);

    private static AgentStateInput Input(
        bool enabled = true, DateTime? attempt = null, DateTime? success = null, string? error = null,
        TimeSpan? skew = null, string[]? degraded = null, string[]? failed = null, double? storage = null) =>
        new(enabled, Interval, attempt, success, error, skew, degraded ?? [], failed ?? [], storage);

    [Fact]
    public void Disabled_WinsOverEverything() =>
        AgentStateEvaluator.Evaluate(Input(enabled: false, error: "x"), Now).State.Should().Be(AgentConnectionState.Disabled);

    [Fact]
    public void NeverPulled_IsPending() =>
        AgentStateEvaluator.Evaluate(Input(), Now).State.Should().Be(AgentConnectionState.Pending);

    [Theory]
    [InlineData(1, AgentConnectionState.Online)]
    [InlineData(5, AgentConnectionState.Online)]    // 2.5 intervals
    [InlineData(6, AgentConnectionState.Stale)]
    [InlineData(20, AgentConnectionState.Stale)]    // 10 intervals
    [InlineData(21, AgentConnectionState.Offline)]
    public void SuccessAge_DrivesOnlineStaleOffline(int minutesAgo, AgentConnectionState expected)
    {
        var success = Now.AddMinutes(-minutesAgo);
        AgentStateEvaluator.Evaluate(Input(attempt: success, success: success), Now).State.Should().Be(expected);
    }

    [Fact]
    public void FailureAfterTheLastSuccess_IsError()
    {
        var result = AgentStateEvaluator.Evaluate(Input(attempt: Now.AddMinutes(-1), success: Now.AddMinutes(-3), error: "refused"), Now);
        result.State.Should().Be(AgentConnectionState.Error);
    }

    [Fact]
    public void OldErrorFollowedBySuccess_IsOnline()
    {
        var t = Now.AddMinutes(-1);
        AgentStateEvaluator.Evaluate(Input(attempt: t, success: t, error: "earlier"), Now).State.Should().Be(AgentConnectionState.Online);
    }

    [Fact]
    public void Warnings_CoverSkewCollectorsAndStorage()
    {
        var t = Now.AddMinutes(-1);
        var result = AgentStateEvaluator.Evaluate(
            Input(attempt: t, success: t, skew: TimeSpan.FromMinutes(-3), degraded: ["perf.counters"], failed: ["iis"], storage: 0.9), Now);

        result.Warnings.Should().HaveCount(4);
        result.Warnings.Should().Contain(w => w.Contains("agent behind", StringComparison.Ordinal));
        result.Warnings.Should().Contain(w => w.Contains("iis is failing", StringComparison.Ordinal));
        result.Warnings.Should().Contain(w => w.Contains("perf.counters is degraded", StringComparison.Ordinal));
        result.Warnings.Should().Contain(w => w.Contains("80%", StringComparison.Ordinal));
    }

    [Fact]
    public void SmallSkew_IsNotWarnedAbout()
    {
        var t = Now.AddMinutes(-1);
        AgentStateEvaluator.Evaluate(Input(attempt: t, success: t, skew: TimeSpan.FromSeconds(20)), Now).Warnings.Should().BeEmpty();
    }
}

public class RetryPolicyTests
{
    [Theory]
    [InlineData(0, 120)]
    [InlineData(1, 120)]
    [InlineData(2, 240)]
    [InlineData(3, 480)]
    [InlineData(4, 900)]   // capped at 15 min
    [InlineData(500, 900)]
    public void Delay_DoublesPerFailure_UpToTheCap(int failures, int expectedSeconds) =>
        RetryPolicy.Delay(TimeSpan.FromSeconds(120), failures).Should().Be(TimeSpan.FromSeconds(expectedSeconds));

    [Fact]
    public void Delay_NeverDropsBelowTheInterval_WhenTheIntervalExceedsTheCap() =>
        RetryPolicy.Delay(TimeSpan.FromHours(1), 3).Should().Be(TimeSpan.FromHours(1));
}

public class UnitsTests
{
    [Theory]
    [InlineData(3.5, "3.5 req/s")]
    [InlineData(0.2, "12.0 req/min")]
    [InlineData(15.0 / 86400, "0.63 req/h")]
    [InlineData(0, "0 req/s")]
    public void Rate_PicksAReadableUnit(double perSecond, string expected) => Units.Rate(perSecond, "req").Should().Be(expected);

    [Theory]
    [InlineData(830, "830 ms")]
    [InlineData(11330, "11.3 s")]
    [InlineData(240_000, "4 min")]
    public void Milliseconds_SwitchToSecondsAndMinutes(double ms, string expected) => Units.Milliseconds(ms).Should().Be(expected);

    [Fact]
    public void Count_IsWholeWithSeparators() => Units.Count(12345).Should().Be("12,345");

    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(1536, "1.5 KB")]
    [InlineData(34359738368, "32.0 GB")]
    [InlineData(-2048, "-2.0 KB")]
    [InlineData(double.NaN, "–")]
    public void Bytes(double value, string expected) => Units.Bytes(value).Should().Be(expected);

    [Theory]
    [InlineData(4.2, "ms", "4.2 ms")]
    [InlineData(42.25, "%", "42.3%")]   // invariant culture, round-half-away
    [InlineData(1234.5, "Mbps", "1235 Mbps")]
    [InlineData(0.5, null, "0.5")]
    public void Number(double value, string? unit, string expected) => Units.Number(value, unit).Should().Be(expected);

    [Theory]
    [InlineData(0, 25, "%", "0%")]
    [InlineData(50, 25, "%", "50%")]
    [InlineData(5, 2.5, "ms", "5.0 ms")]
    [InlineData(0.5, 0.25, null, "0.50")]
    public void Tick_UsesTheStepsDecimals(double value, double step, string? unit, string expected) =>
        Units.Tick(value, step, unit).Should().Be(expected);

    [Theory]
    [InlineData(45, "45 s")]
    [InlineData(60, "1 min")]
    [InlineData(725, "12 min")]
    [InlineData(11100, "3 h 5 min")]
    [InlineData(187200, "2 d 4 h")]
    public void Duration(int seconds, string expected) => Units.Duration(TimeSpan.FromSeconds(seconds)).Should().Be(expected);

    [Fact]
    public void Ago_HandlesNever() => Units.Ago(null, DateTime.UtcNow).Should().Be("never");
}
