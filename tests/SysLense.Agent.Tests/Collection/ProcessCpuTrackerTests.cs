using SysLense.Agent.Collection;
using SysLense.Agent.Collectors;

namespace SysLense.Agent.Tests.Collection;

public class ProcessCpuTrackerTests
{
    private static readonly DateTime T0 = new(2025, 11, 25, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Start = T0.AddHours(-1);

    private static ProcessReading P(int pid, double cpuSeconds, long privateBytes = 100, DateTime? start = null, string name = "app") =>
        new(pid, name, start ?? Start, TimeSpan.FromSeconds(cpuSeconds), privateBytes, privateBytes, null);

    [Fact]
    public void FirstSample_HasNoCpu()
    {
        var r = new ProcessCpuTracker().Update([P(10, 5)], T0, 8);
        r.Single().CpuPct.Should().BeNull();
    }

    [Fact]
    public void CpuPercent_IsCpuTimeOverWallTimeTimesProcessors()
    {
        var t = new ProcessCpuTracker();
        t.Update([P(10, 100)], T0, 8);

        // 48 CPU-seconds in 60 s on 8 processors = 10 %.
        var r = t.Update([P(10, 148)], T0.AddSeconds(60), 8);

        r.Single().CpuPct.Should().BeApproximately(10, 1e-9);
        t.LastIntervalSeconds.Should().Be(60);
    }

    [Fact]
    public void PidReuse_WithDifferentStartTime_IsANewProcess()
    {
        var t = new ProcessCpuTracker();
        t.Update([P(10, 100)], T0, 8);

        var r = t.Update([P(10, 1, start: T0.AddSeconds(30))], T0.AddSeconds(60), 8);

        r.Single().CpuPct.Should().BeNull();
    }

    [Fact]
    public void CpuPercent_IsClampedAndGuarded()
    {
        ProcessCpuTracker.CpuPercent(TimeSpan.FromSeconds(1000), TimeSpan.FromSeconds(1), 1).Should().Be(100);
        ProcessCpuTracker.CpuPercent(TimeSpan.FromSeconds(1), TimeSpan.Zero, 4).Should().BeNull();
        ProcessCpuTracker.CpuPercent(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), 0).Should().BeNull();
    }

    [Fact]
    public void BuildPayload_TakesTopN_ExcludesIdle_AndReportsAgentFootprint()
    {
        var processes = new List<ProcessCpu>
        {
            new(P(0, 0, 0, name: "Idle"), 95),
            new(P(1, 0, 500, name: "sqlservr"), 30),
            new(P(2, 0, 900, name: "w3wp") with { AppPool = "Pool1" }, 50),
            new(P(3, 0, 100, name: "svchost"), 0),
            new(P(4, 0, 50, name: "syslense-agent"), 0.2),
        };

        var payload = ProcessesCollector.BuildPayload(processes, T0, 60, top: 2, selfPid: 4);

        payload.TopByCpu.Select(p => p.Name).Should().Equal("w3wp", "sqlservr");
        payload.TopByCpu[0].AppPool.Should().Be("Pool1");
        payload.TopByMemory.Select(p => p.Name).Should().Equal("w3wp", "sqlservr");
        payload.Agent.CpuPct.Should().Be(0.2);
        payload.Agent.PrivateBytes.Should().Be(50);
        payload.IntervalSeconds.Should().Be(60);
    }
}
