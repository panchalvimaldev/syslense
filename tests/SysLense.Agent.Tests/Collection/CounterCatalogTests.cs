using SysLense.Agent.Collection;
using SysLense.Contracts;

namespace SysLense.Agent.Tests.Collection;

public class CounterCatalogTests
{
    private static IReadOnlyList<MetricSample> Map(params CounterReading[] readings) =>
        CounterCatalog.Map(CounterCatalog.Default, readings);

    [Fact]
    public void Cpu_TotalAndBusiestCore_AreDerived_GroupTotalsIgnored()
    {
        var samples = Map(
            new(CounterCatalog.ProcessorTime, "_Total", 25),
            new(CounterCatalog.ProcessorTime, "0,_Total", 99),
            new(CounterCatalog.ProcessorTime, "0,0", 10),
            new(CounterCatalog.ProcessorTime, "0,1", 80));

        samples.Should().BeEquivalentTo(new[]
        {
            new MetricSample(MetricNames.CpuTotalPct, null, 25),
            new MetricSample(MetricNames.CpuCoreMaxPct, null, 80),
        });
    }

    [Fact]
    public void DiskLatency_IsConvertedToMilliseconds_AndKeepsInstance()
    {
        var samples = Map(new CounterReading(@"\PhysicalDisk(*)\Avg. Disk sec/Read", "0 C:", 0.012));

        samples.Should().ContainSingle().Which.Should().Be(new MetricSample(MetricNames.DiskReadLatencyMs, "0 C:", 12));
    }

    [Fact]
    public void MachineWideCounters_HaveNoInstance()
    {
        var samples = Map(new CounterReading(@"\Memory\Available Bytes", string.Empty, 4e9),
            new(@"\Paging File(_Total)\% Usage", "_Total", 12));

        samples.Should().BeEquivalentTo(new[]
        {
            new MetricSample(MetricNames.MemAvailableBytes, null, 4e9),
            new MetricSample(MetricNames.PagingUsagePct, null, 12),
        });
    }

    [Fact]
    public void UnknownPaths_AreIgnored() =>
        Map(new CounterReading(@"\Foo\Bar", "", 1)).Should().BeEmpty();

    [Fact]
    public void Catalog_CoversSpecSection5_1()
    {
        var metrics = CounterCatalog.Default.Select(s => s.Metric).Where(m => m is not null).ToHashSet();
        metrics.Should().Contain([
            MetricNames.CpuQueueLength, MetricNames.MemAvailableBytes, MetricNames.MemCommittedBytes,
            MetricNames.MemCommitLimitBytes, MetricNames.PagingUsagePct, MetricNames.DiskReadsPerSec,
            MetricNames.DiskWritesPerSec, MetricNames.DiskReadBytesPerSec, MetricNames.DiskWriteBytesPerSec,
            MetricNames.DiskReadLatencyMs, MetricNames.DiskWriteLatencyMs, MetricNames.DiskQueueLength,
        ]);
        CounterCatalog.Default.Should().OnlyHaveUniqueItems(s => s.Path);
    }
}
