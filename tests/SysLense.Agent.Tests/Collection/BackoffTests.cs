using SysLense.Agent.Collection;

namespace SysLense.Agent.Tests.Collection;

public class BackoffTests
{
    [Fact]
    public void NoFailures_UsesInterval() =>
        Backoff.Compute(TimeSpan.FromSeconds(5), 0).Should().Be(TimeSpan.FromSeconds(5));

    [Fact]
    public void Failures_DoubleTheDelay_UpToTheCap()
    {
        var i = TimeSpan.FromSeconds(5);
        Backoff.Compute(i, 1).Should().Be(TimeSpan.FromSeconds(5));
        Backoff.Compute(i, 2).Should().Be(TimeSpan.FromSeconds(10));
        Backoff.Compute(i, 4).Should().Be(TimeSpan.FromSeconds(40));
        Backoff.Compute(i, 50).Should().Be(Backoff.Cap);
    }

    [Fact]
    public void LongIntervals_AreNotShortenedByTheCap() =>
        Backoff.Compute(TimeSpan.FromHours(1), 3).Should().Be(TimeSpan.FromHours(1));
}
