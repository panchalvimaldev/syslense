using SysLense.Contracts;

namespace SysLense.Agent.Collection;

/// <summary>One value read from a performance counter.</summary>
/// <param name="Path">The English counter path it was read from (as in <see cref="CounterCatalog"/>).</param>
/// <param name="Instance">Instance name (empty for single-instance counters).</param>
/// <param name="Value">Formatted value.</param>
internal sealed record CounterReading(string Path, string Instance, double Value);

/// <summary>A metric sample derived from counter readings.</summary>
internal sealed record MetricSample(string Metric, string? Instance, double Value);

/// <summary>Definition of a counter to read and how it maps to a metric.</summary>
/// <param name="Path">English counter path (resolved with PdhAddEnglishCounter, so it works on any OS language).</param>
/// <param name="Metric">Target metric, or null for counters with custom mapping (CPU).</param>
/// <param name="Scale">Multiplier applied to the value (e.g. seconds → milliseconds).</param>
/// <param name="PerInstance">True to keep the instance (disks); false for machine-wide counters.</param>
internal sealed record CounterSpec(string Path, string? Metric, double Scale = 1, bool PerInstance = false);

/// <summary>The SPEC §5.1 counter set and the pure mapping from readings to metric samples.</summary>
internal static class CounterCatalog
{
    /// <summary>Per-logical-processor CPU; "Processor Information" also covers machines with &gt; 64 logical processors.</summary>
    public const string ProcessorTime = @"\Processor Information(*)\% Processor Time";

    public static IReadOnlyList<CounterSpec> Default { get; } =
    [
        new(ProcessorTime, null),
        new(@"\System\Processor Queue Length", MetricNames.CpuQueueLength),
        new(@"\Memory\Available Bytes", MetricNames.MemAvailableBytes),
        new(@"\Memory\Committed Bytes", MetricNames.MemCommittedBytes),
        new(@"\Memory\Commit Limit", MetricNames.MemCommitLimitBytes),
        new(@"\Memory\Pages/sec", MetricNames.MemPagesPerSec),
        new(@"\Paging File(_Total)\% Usage", MetricNames.PagingUsagePct),
        new(@"\PhysicalDisk(*)\Disk Reads/sec", MetricNames.DiskReadsPerSec, PerInstance: true),
        new(@"\PhysicalDisk(*)\Disk Writes/sec", MetricNames.DiskWritesPerSec, PerInstance: true),
        new(@"\PhysicalDisk(*)\Disk Read Bytes/sec", MetricNames.DiskReadBytesPerSec, PerInstance: true),
        new(@"\PhysicalDisk(*)\Disk Write Bytes/sec", MetricNames.DiskWriteBytesPerSec, PerInstance: true),
        new(@"\PhysicalDisk(*)\Avg. Disk sec/Read", MetricNames.DiskReadLatencyMs, Scale: 1000, PerInstance: true),
        new(@"\PhysicalDisk(*)\Avg. Disk sec/Write", MetricNames.DiskWriteLatencyMs, Scale: 1000, PerInstance: true),
        new(@"\PhysicalDisk(*)\Current Disk Queue Length", MetricNames.DiskQueueLength, PerInstance: true),
    ];

    /// <summary>
    /// Maps raw readings to metric samples. CPU: the <c>_Total</c> instance becomes <see cref="MetricNames.CpuTotalPct"/>,
    /// and the busiest individual logical processor becomes <see cref="MetricNames.CpuCoreMaxPct"/>.
    /// </summary>
    public static IReadOnlyList<MetricSample> Map(IReadOnlyList<CounterSpec> specs, IReadOnlyList<CounterReading> readings)
    {
        var byPath = specs.ToDictionary(s => s.Path, StringComparer.OrdinalIgnoreCase);
        var samples = new List<MetricSample>(readings.Count);
        double? coreMax = null;

        foreach (var r in readings)
        {
            if (!byPath.TryGetValue(r.Path, out var spec))
            {
                continue;
            }

            if (string.Equals(spec.Path, ProcessorTime, StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(r.Instance, "_Total", StringComparison.OrdinalIgnoreCase))
                {
                    samples.Add(new MetricSample(MetricNames.CpuTotalPct, null, r.Value));
                }
                else if (!r.Instance.Contains("_Total", StringComparison.OrdinalIgnoreCase))
                {
                    // Skip per-group totals such as "0,_Total"; keep individual processors like "0,3".
                    coreMax = Math.Max(coreMax ?? double.MinValue, r.Value);
                }

                continue;
            }

            if (spec.Metric is null)
            {
                continue;
            }

            var instance = spec.PerInstance && r.Instance.Length > 0 ? r.Instance : null;
            samples.Add(new MetricSample(spec.Metric, instance, r.Value * spec.Scale));
        }

        if (coreMax is { } max)
        {
            samples.Add(new MetricSample(MetricNames.CpuCoreMaxPct, null, max));
        }

        return samples;
    }
}
