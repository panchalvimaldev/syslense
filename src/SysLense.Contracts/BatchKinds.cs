namespace SysLense.Contracts;

/// <summary>Kinds of batches produced by the Agent. A kind identifies the payload type of a batch.</summary>
public static class BatchKinds
{
    /// <summary>Per-minute aggregates of Windows performance counters (<see cref="Payloads.MetricsPayload"/>).</summary>
    public const string PerfCounters = "perf.counters";

    /// <summary>Per-minute network totals and rates per adapter (<see cref="Payloads.MetricsPayload"/>).</summary>
    public const string PerfNetwork = "perf.network";

    /// <summary>Top processes by CPU and private memory (<see cref="Payloads.ProcessesPayload"/>).</summary>
    public const string PerfProcesses = "perf.processes";

    /// <summary>Logical disk free space (<see cref="Payloads.DiskSpacePayload"/>).</summary>
    public const string PerfDiskSpace = "perf.diskspace";

    /// <summary>Hardware / OS snapshot (<see cref="Payloads.HostSnapshotPayload"/>).</summary>
    public const string HostSnapshot = "host.snapshot";

    /// <summary>All kinds known to this contract version.</summary>
    public static IReadOnlyList<string> All { get; } =
        [PerfCounters, PerfNetwork, PerfProcesses, PerfDiskSpace, HostSnapshot];

    /// <summary>
    /// True if <paramref name="kind"/> is syntactically valid (lower-case letters, digits, '.', '-', '_'; 1–64 chars).
    /// Unknown but well-formed kinds are allowed so newer servers can ask older agents.
    /// </summary>
    public static bool IsWellFormed(string? kind)
    {
        if (string.IsNullOrEmpty(kind) || kind.Length > 64)
        {
            return false;
        }

        foreach (var c in kind)
        {
            if (c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '.' or '-' or '_'))
            {
                return false;
            }
        }

        return true;
    }
}
