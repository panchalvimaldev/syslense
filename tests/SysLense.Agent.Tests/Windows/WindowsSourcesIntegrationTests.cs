using SysLense.Agent.Collection;
using SysLense.Agent.Windows;
using SysLense.Contracts;

namespace SysLense.Agent.Tests.Windows;

/// <summary>Smoke tests against the real OS APIs (PDH, process list, registry). Run on any Windows machine / CI agent.</summary>
[Trait("Category", "Integration")]
public class WindowsSourcesIntegrationTests
{
    [Fact]
    public async Task Pdh_ReadsTheCatalog_WithEnglishNames()
    {
        using var source = new PdhCounterSource(CounterCatalog.Default.Select(s => s.Path));
        source.Collect(); // first sample primes rate counters
        await Task.Delay(300, TestContext.Current.CancellationToken);

        var samples = CounterCatalog.Map(CounterCatalog.Default, source.Collect());

        samples.Should().Contain(s => s.Metric == MetricNames.CpuTotalPct && s.Value >= 0 && s.Value <= 100);
        samples.Should().Contain(s => s.Metric == MetricNames.CpuCoreMaxPct);
        samples.Should().Contain(s => s.Metric == MetricNames.MemAvailableBytes && s.Value > 0);
        samples.Should().Contain(s => s.Metric == MetricNames.MemCommitLimitBytes && s.Value > 0);
        samples.Should().Contain(s => s.Metric == MetricNames.DiskReadsPerSec && s.Instance == "_Total");
    }

    [Fact]
    public void Pdh_ReportsUnknownCountersAsUnavailable_InsteadOfFailing()
    {
        using var source = new PdhCounterSource([@"\Memory\Available Bytes", @"\No Such Object\No Such Counter"]);

        source.Unavailable.Should().ContainKey(@"\No Such Object\No Such Counter");
        source.Collect().Should().Contain(r => r.Path == @"\Memory\Available Bytes");
    }

    [Fact]
    public void Processes_IncludeThisProcess_WithCpuAndMemory()
    {
        var self = new WindowsProcessSource().Read().Single(p => p.Pid == Environment.ProcessId);

        self.TotalCpu.Should().NotBeNull();
        self.StartTimeUtc.Should().NotBeNull();
        self.PrivateBytes.Should().BePositive();
    }

    [Fact]
    public void CommandLine_OfThisProcess_IsReadable() =>
        ProcessCommandLine.TryGet(Environment.ProcessId).Should().NotBeNullOrWhiteSpace();

    [Fact]
    public void HostSnapshot_HasHardwareAndOsFacts()
    {
        var now = DateTime.UtcNow;
        var s = new WindowsHostInfoSource().Read(now);

        s.LogicalProcessors.Should().Be(Environment.ProcessorCount);
        s.TotalPhysicalMemoryBytes.Should().BeGreaterThan(512L << 20);
        s.OsBuild.Should().BePositive();
        s.CpuModel.Should().NotBeNullOrWhiteSpace();
        s.LastBootUtc.Should().BeBefore(now);
        s.TimeZoneId.Should().Be(TimeZoneInfo.Local.Id);
    }

    [Fact]
    public void Volumes_IncludeTheSystemDrive()
    {
        var volumes = new WindowsVolumeSource().Read(out _);
        var systemRoot = Path.GetPathRoot(Environment.SystemDirectory)!;

        volumes.Should().Contain(v => string.Equals(v.Name, systemRoot, StringComparison.OrdinalIgnoreCase) && v.TotalBytes > 0);
    }

    [Fact]
    public void Network_ReadsWithoutThrowing() =>
        new WindowsNetworkSource().Read().Should().OnlyContain(a => a.BytesIn >= 0 && a.BytesOut >= 0);

    [Fact]
    public void Network_InterfaceTableLayout_MatchesDotNetInterfaceIds()
    {
        // Validates the MIB_IF_ROW2 offsets: every GUID read from GetIfTable2 must be a real interface id.
        var table = WindowsNetworkSource.ReadInterfaceTable();
        var dotnetIds = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .Select(n => n.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

        table.Should().NotBeEmpty();
        table.Select(r => r.Id).Should().Contain(id => dotnetIds.Contains(id));
        table.Where(r => r.IsFilter).Select(r => r.Id).Should().OnlyContain(id => dotnetIds.Contains(id));
    }

    [Fact]
    public void Network_ExcludesNdisFilterLayers()
    {
        var filters = WindowsNetworkSource.FilterInterfaceIds();
        new WindowsNetworkSource().Read().Should().NotContain(a => filters.Contains(a.Id));
    }
}
