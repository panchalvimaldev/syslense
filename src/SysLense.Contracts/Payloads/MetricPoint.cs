namespace SysLense.Contracts.Payloads;

/// <summary>Per-minute aggregate of one metric (optionally for one instance, e.g. a disk or adapter).</summary>
/// <param name="Metric">Metric name, see <see cref="MetricNames"/>.</param>
/// <param name="Instance">Instance (disk, adapter) or null for machine-wide metrics.</param>
/// <param name="MinuteUtc">Start of the minute, UTC.</param>
/// <param name="Avg">Average of the samples.</param>
/// <param name="Min">Minimum sample.</param>
/// <param name="Max">Maximum sample.</param>
/// <param name="Samples">Number of samples aggregated.</param>
/// <param name="Sum">For cumulative quantities (e.g. network bytes): exact total in the minute; otherwise null.</param>
public sealed record MetricPoint(
    string Metric,
    string? Instance,
    DateTime MinuteUtc,
    double Avg,
    double Min,
    double Max,
    int Samples,
    double? Sum = null);

/// <summary>Payload of <see cref="BatchKinds.PerfCounters"/> and <see cref="BatchKinds.PerfNetwork"/> batches.</summary>
/// <param name="Points">The per-minute points.</param>
public sealed record MetricsPayload(IReadOnlyList<MetricPoint> Points);
