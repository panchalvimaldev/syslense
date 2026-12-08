using System.Net.NetworkInformation;
using Microsoft.Extensions.Options;
using SysLense.Agent.Collection;
using SysLense.Agent.Configuration;
using SysLense.Agent.Storage;
using SysLense.Contracts;
using SysLense.Contracts.Payloads;

namespace SysLense.Agent.Collectors;

/// <summary>
/// Network bytes in/out per adapter from cumulative OS counters (exact totals, resets handled).
/// Loopback and tunnel adapters are excluded. Stores per-minute rate avg/min/max plus the exact byte sum.
/// </summary>
internal sealed class NetworkCollector(
    INetworkSource source,
    IBatchStore store,
    IOptions<AgentOptions> options) : Collector
{
    private readonly MinuteAggregator _aggregator = new();
    private readonly CumulativeDeltaTracker _tracker = new();

    public override string Name => "perf.network";

    public override TimeSpan Interval => TimeSpan.FromSeconds(options.Value.Collectors.Network.IntervalSeconds);

    public override bool Enabled => options.Value.Collectors.Network.Enabled;

    internal static bool IsIncluded(NetworkInterfaceType type) =>
        type is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel);

    public override async Task CollectAsync(CollectorContext context, CancellationToken cancellationToken)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var adapter in source.Read())
        {
            if (!IsIncluded(adapter.Type) || adapter.BytesIn < 0 || adapter.BytesOut < 0)
            {
                continue;
            }

            Track(adapter, "in", (ulong)adapter.BytesIn, MetricNames.NetBytesInPerSec, context.NowUtc, seen);
            Track(adapter, "out", (ulong)adapter.BytesOut, MetricNames.NetBytesOutPerSec, context.NowUtc, seen);
        }

        _tracker.RetainOnly(seen);
        await StoreAsync(_aggregator.FlushCompleted(context.NowUtc), context.NowUtc, cancellationToken).ConfigureAwait(false);
    }

    public override Task FlushAsync(CollectorContext context, CancellationToken cancellationToken) =>
        StoreAsync(_aggregator.FlushAll(), context.NowUtc, cancellationToken);

    private void Track(AdapterCounters adapter, string direction, ulong value, string metric, DateTime nowUtc, HashSet<string> seen)
    {
        var key = adapter.Id + ":" + direction;
        seen.Add(key);
        if (_tracker.Update(key, value, nowUtc) is { } delta)
        {
            _aggregator.Add(metric, adapter.Name, nowUtc, delta.Delta / delta.Seconds, delta.Delta);
        }
    }

    private async Task StoreAsync(IReadOnlyList<MetricPoint> points, DateTime nowUtc, CancellationToken cancellationToken)
    {
        if (points.Count > 0)
        {
            await store.AppendAsync(BatchKinds.PerfNetwork, nowUtc, new MetricsPayload(points),
                ContractsJsonContext.Default.MetricsPayload, cancellationToken).ConfigureAwait(false);
        }
    }
}
