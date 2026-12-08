using System.Collections.Concurrent;
using SysLense.Contracts.Api;

namespace SysLense.Agent.Collectors;

/// <summary>Thread-safe store of collector health, read by /v1/health.</summary>
internal sealed class CollectorHealthRegistry
{
    private readonly ConcurrentDictionary<string, CollectorHealth> _health = new(StringComparer.Ordinal);

    public void Register(string name, bool enabled) =>
        _health[name] = new CollectorHealth(name, enabled ? CollectorStatus.Starting : CollectorStatus.Disabled,
            null, null, 0, null);

    public void ReportSuccess(string name, DateTime nowUtc, string? degradedMessage) =>
        _health.AddOrUpdate(name,
            _ => Success(name, nowUtc, degradedMessage),
            (_, _) => Success(name, nowUtc, degradedMessage));

    public CollectorHealth ReportFailure(string name, DateTime nowUtc, string message) =>
        _health.AddOrUpdate(name,
            _ => new CollectorHealth(name, CollectorStatus.Failed, nowUtc, null, 1, message),
            (_, old) => old with
            {
                Status = CollectorStatus.Failed,
                LastRunUtc = nowUtc,
                ConsecutiveFailures = old.ConsecutiveFailures + 1,
                Message = message,
            });

    public IReadOnlyList<CollectorHealth> Snapshot() =>
        _health.Values.OrderBy(h => h.Name, StringComparer.Ordinal).ToList();

    private static CollectorHealth Success(string name, DateTime nowUtc, string? degraded) =>
        new(name, degraded is null ? CollectorStatus.Ok : CollectorStatus.Degraded, nowUtc, nowUtc, 0, degraded);
}
