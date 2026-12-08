using Microsoft.Extensions.Logging.Abstractions;
using SysLense.Agent.Collectors;
using SysLense.Contracts.Api;

namespace SysLense.Agent.Tests.Collectors;

public class CollectorRunnerTests
{
    private sealed class TestCollector(string name, Func<CollectorContext, Task> run, bool enabled = true) : Collector
    {
        public int Runs;
        public int Flushes;

        public override string Name => name;
        public override TimeSpan Interval => TimeSpan.FromMilliseconds(10);
        public override bool Enabled => enabled;

        public override Task CollectAsync(CollectorContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Runs);
            return run(context);
        }

        public override Task FlushAsync(CollectorContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Flushes);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task FailingCollector_DoesNotStopOthers_AndHealthReflectsEachState()
    {
        var ct = TestContext.Current.CancellationToken;
        var good = new TestCollector("good", _ => Task.CompletedTask);
        var degraded = new TestCollector("degraded", c =>
        {
            c.ReportDegraded("no page file");
            return Task.CompletedTask;
        });
        var bad = new TestCollector("bad", _ => throw new InvalidOperationException("boom"));
        var off = new TestCollector("off", _ => Task.CompletedTask, enabled: false);
        var health = new CollectorHealthRegistry();
        using var runner = new CollectorRunner([good, degraded, bad, off], health, TimeProvider.System,
            NullLogger<CollectorRunner>.Instance);

        await runner.StartAsync(ct);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while ((good.Runs < 5 || bad.Runs < 2) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10, ct);
        }

        await runner.StopAsync(ct);

        good.Runs.Should().BeGreaterThanOrEqualTo(5);
        bad.Runs.Should().BeGreaterThanOrEqualTo(2);
        off.Runs.Should().Be(0);
        good.Flushes.Should().Be(1);

        var byName = health.Snapshot().ToDictionary(h => h.Name);
        byName["good"].Status.Should().Be(CollectorStatus.Ok);
        byName["degraded"].Status.Should().Be(CollectorStatus.Degraded);
        byName["degraded"].Message.Should().Be("no page file");
        byName["bad"].Status.Should().Be(CollectorStatus.Failed);
        byName["bad"].ConsecutiveFailures.Should().BeGreaterThanOrEqualTo(2);
        byName["bad"].Message.Should().Be("boom");
        byName["bad"].LastSuccessUtc.Should().BeNull();
        byName["off"].Status.Should().Be(CollectorStatus.Disabled);
    }

    [Fact]
    public void Recovery_ResetsFailureCount()
    {
        var health = new CollectorHealthRegistry();
        var t = DateTime.UtcNow;
        health.ReportFailure("c", t, "x");
        health.ReportFailure("c", t, "x");

        health.ReportSuccess("c", t, null);

        var h = health.Snapshot().Single();
        h.Status.Should().Be(CollectorStatus.Ok);
        h.ConsecutiveFailures.Should().Be(0);
        h.Message.Should().BeNull();
    }
}
