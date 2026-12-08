namespace SysLense.Contracts.Payloads;

/// <summary>One process in a top-N list.</summary>
/// <param name="Pid">Process id.</param>
/// <param name="Name">Process name without extension (e.g. <c>w3wp</c>).</param>
/// <param name="AppPool">IIS application pool for <c>w3wp</c> processes, otherwise null.</param>
/// <param name="CpuPct">Average CPU over the interval, percent of all logical processors; null on the first observation.</param>
/// <param name="PrivateBytes">Private bytes at sample time.</param>
/// <param name="WorkingSetBytes">Working set at sample time.</param>
public sealed record ProcessSample(
    int Pid,
    string Name,
    string? AppPool,
    double? CpuPct,
    long PrivateBytes,
    long WorkingSetBytes);

/// <summary>Footprint of the Agent itself (SPEC §5.7 targets: &lt; 1% CPU, &lt; 100 MB RAM).</summary>
/// <param name="CpuPct">Agent CPU over the interval, percent of all logical processors.</param>
/// <param name="PrivateBytes">Agent private bytes.</param>
/// <param name="WorkingSetBytes">Agent working set.</param>
public sealed record AgentFootprint(double? CpuPct, long PrivateBytes, long WorkingSetBytes);

/// <summary>Payload of <see cref="BatchKinds.PerfProcesses"/> batches.</summary>
/// <param name="TimestampUtc">Sample time, UTC.</param>
/// <param name="IntervalSeconds">Seconds since the previous sample (CPU averaging window); 0 on the first sample.</param>
/// <param name="TopByCpu">Top processes by CPU.</param>
/// <param name="TopByMemory">Top processes by private bytes.</param>
/// <param name="Agent">The Agent's own footprint.</param>
public sealed record ProcessesPayload(
    DateTime TimestampUtc,
    double IntervalSeconds,
    IReadOnlyList<ProcessSample> TopByCpu,
    IReadOnlyList<ProcessSample> TopByMemory,
    AgentFootprint Agent);
