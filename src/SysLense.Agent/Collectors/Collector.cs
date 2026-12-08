namespace SysLense.Agent.Collectors;

/// <summary>Per-run context handed to a collector.</summary>
internal sealed class CollectorContext(DateTime nowUtc)
{
    private readonly List<string> _degraded = [];

    /// <summary>Time of this run (UTC).</summary>
    public DateTime NowUtc { get; } = nowUtc;

    /// <summary>Reasons the run produced partial data, or null if none.</summary>
    public string? DegradedMessage => _degraded.Count == 0 ? null : string.Join("; ", _degraded);

    /// <summary>Records that some data was unavailable (the run still counts as successful).</summary>
    public void ReportDegraded(string reason) => _degraded.Add(reason);
}

/// <summary>
/// A periodic, failure-isolated collector. Exceptions thrown by <see cref="CollectAsync"/> are caught by the
/// <see cref="CollectorRunner"/>, recorded in health and retried with back-off; they never affect other collectors.
/// </summary>
internal abstract class Collector
{
    public abstract string Name { get; }

    public abstract TimeSpan Interval { get; }

    public abstract bool Enabled { get; }

    public abstract Task CollectAsync(CollectorContext context, CancellationToken cancellationToken);

    /// <summary>Called once on shutdown to persist partial data (e.g. the current minute).</summary>
    public virtual Task FlushAsync(CollectorContext context, CancellationToken cancellationToken) => Task.CompletedTask;
}
