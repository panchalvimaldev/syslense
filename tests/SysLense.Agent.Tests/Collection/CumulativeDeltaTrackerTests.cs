using SysLense.Agent.Collection;

namespace SysLense.Agent.Tests.Collection;

public class CumulativeDeltaTrackerTests
{
    private static readonly DateTime T0 = new(2025, 11, 25, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void FirstReading_ProducesNoDelta()
    {
        new CumulativeDeltaTracker().Update("a", 1000, T0).Should().BeNull();
    }

    [Fact]
    public void NormalIncrease_ProducesExactDelta()
    {
        var t = new CumulativeDeltaTracker();
        t.Update("a", 1000, T0);

        var d = t.Update("a", 6000, T0.AddSeconds(5));

        d.Should().Be(new CounterDelta(5000, 5, DeltaKind.Normal));
    }

    [Fact]
    public void Reset_CountsTheNewValueAsTheDelta()
    {
        var t = new CumulativeDeltaTracker();
        t.Update("a", 50_000, T0);

        var d = t.Update("a", 300, T0.AddSeconds(5))!.Value;

        d.Kind.Should().Be(DeltaKind.Reset);
        d.Delta.Should().Be(300);
    }

    [Fact]
    public void Wrap32_IsDetectedWhenPlausible()
    {
        var t = new CumulativeDeltaTracker();
        t.Update("a", uint.MaxValue - 99, T0);

        var d = t.Update("a", 400, T0.AddSeconds(5))!.Value;

        d.Kind.Should().Be(DeltaKind.Wrapped32);
        d.Delta.Should().Be(500);
    }

    [Fact]
    public void LargeCounterGoingBackwards_IsAReset_NotAWrap()
    {
        // Above 32-bit range: must be a 64-bit counter, so going backwards can only be a reset.
        CumulativeDeltaTracker.Compute(10_000_000_000UL, 1_000, 5).Kind.Should().Be(DeltaKind.Reset);
    }

    [Fact]
    public void SmallCounterGoingBackwards_IsAReset()
    {
        // Lower half of the 32-bit range: a wrap would imply ~4 GB in 5 s, but the rule requires the previous
        // value to be in the upper half, so this is a reset.
        CumulativeDeltaTracker.Compute(1_000_000, 10, 5).Kind.Should().Be(DeltaKind.Reset);
    }

    [Fact]
    public void ClockGoingBackwards_RebaselinesWithoutDelta()
    {
        var t = new CumulativeDeltaTracker();
        t.Update("a", 1000, T0);

        t.Update("a", 2000, T0.AddSeconds(-5)).Should().BeNull();
        t.Update("a", 2500, T0).Should().Be(new CounterDelta(500, 5, DeltaKind.Normal));
    }

    [Fact]
    public void RetainOnly_ForgetsRemovedKeys_SoTheyRebaseline()
    {
        var t = new CumulativeDeltaTracker();
        t.Update("a", 1000, T0);
        t.Update("b", 1000, T0);

        t.RetainOnly(new HashSet<string> { "b" });

        t.Update("a", 5000, T0.AddSeconds(5)).Should().BeNull();
        t.Update("b", 5000, T0.AddSeconds(5)).Should().NotBeNull();
    }
}
