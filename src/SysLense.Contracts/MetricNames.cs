namespace SysLense.Contracts;

/// <summary>
/// Stable metric names used in <see cref="Payloads.MetricPoint.Metric"/>. Units are part of the name.
/// Per-instance metrics (disks, adapters) carry the instance in <see cref="Payloads.MetricPoint.Instance"/>;
/// for disks the instance <c>_Total</c> is the sum over all disks.
/// </summary>
public static class MetricNames
{
    /// <summary>Total CPU utilisation, percent of all logical processors.</summary>
    public const string CpuTotalPct = "cpu.total.pct";
    /// <summary>Busiest single logical processor at each sample, percent.</summary>
    public const string CpuCoreMaxPct = "cpu.core.max.pct";
    /// <summary>Processor queue length (threads).</summary>
    public const string CpuQueueLength = "cpu.queue.length";

    /// <summary>Available physical memory, bytes.</summary>
    public const string MemAvailableBytes = "mem.available.bytes";
    /// <summary>Committed virtual memory, bytes.</summary>
    public const string MemCommittedBytes = "mem.committed.bytes";
    /// <summary>Commit limit (RAM + page files), bytes.</summary>
    public const string MemCommitLimitBytes = "mem.commit_limit.bytes";
    /// <summary>Hard page faults resolved from disk, pages/s.</summary>
    public const string MemPagesPerSec = "mem.pages.per_sec";
    /// <summary>Page file usage, percent (instance <c>_Total</c>).</summary>
    public const string PagingUsagePct = "paging.usage.pct";

    /// <summary>Disk reads per second.</summary>
    public const string DiskReadsPerSec = "disk.reads.per_sec";
    /// <summary>Disk writes per second.</summary>
    public const string DiskWritesPerSec = "disk.writes.per_sec";
    /// <summary>Disk read bytes per second.</summary>
    public const string DiskReadBytesPerSec = "disk.read_bytes.per_sec";
    /// <summary>Disk write bytes per second.</summary>
    public const string DiskWriteBytesPerSec = "disk.write_bytes.per_sec";
    /// <summary>Average read latency, milliseconds.</summary>
    public const string DiskReadLatencyMs = "disk.read_latency.ms";
    /// <summary>Average write latency, milliseconds.</summary>
    public const string DiskWriteLatencyMs = "disk.write_latency.ms";
    /// <summary>Current disk queue length.</summary>
    public const string DiskQueueLength = "disk.queue.length";

    /// <summary>Network bytes received per second; <see cref="Payloads.MetricPoint.Sum"/> is the exact byte total in the minute.</summary>
    public const string NetBytesInPerSec = "net.bytes_in.per_sec";
    /// <summary>Network bytes sent per second; <see cref="Payloads.MetricPoint.Sum"/> is the exact byte total in the minute.</summary>
    public const string NetBytesOutPerSec = "net.bytes_out.per_sec";
}
