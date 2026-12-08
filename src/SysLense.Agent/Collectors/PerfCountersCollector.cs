using Microsoft.Extensions.Options;
using SysLense.Agent.Collection;
using SysLense.Agent.Configuration;
using SysLense.Agent.Storage;
using SysLense.Contracts;
using SysLense.Contracts.Payloads;

namespace SysLense.Agent.Collectors;

/// <summary>Samples Windows performance counters (SPEC §5.1) and stores per-minute avg/min/max.</summary>
internal sealed class PerfCountersCollector(
    ICounterSourceFactory sourceFactory,
    IBatchStore store,
    IOptions<AgentOptions> options) : Collector, IDisposable
{
    private readonly MinuteAggregator _aggregator = new();
    private readonly IReadOnlyList<CounterSpec> _specs = CounterCatalog.Default;
    private ICounterSource? _source;

    public override string Name => "perf.counters";

    public override TimeSpan Interval => TimeSpan.FromSeconds(options.Value.Collectors.Counters.IntervalSeconds);

    public override bool Enabled => options.Value.Collectors.Counters.Enabled;

    public override async Task CollectAsync(CollectorContext context, CancellationToken cancellationToken)
    {
        IReadOnlyList<CounterReading> readings;
        try
        {
            _source ??= sourceFactory.Create(_specs);
            readings = _source.Collect();
        }
        catch
        {
            // Start from a fresh query on the next attempt.
            _source?.Dispose();
            _source = null;
            throw;
        }

        foreach (var (path, reason) in _source.Unavailable)
        {
            context.ReportDegraded($"{path}: {reason}");
        }

        foreach (var s in CounterCatalog.Map(_specs, readings))
        {
            _aggregator.Add(s.Metric, s.Instance, context.NowUtc, s.Value);
        }

        await StoreAsync(_aggregator.FlushCompleted(context.NowUtc), context.NowUtc, cancellationToken).ConfigureAwait(false);
    }

    public override Task FlushAsync(CollectorContext context, CancellationToken cancellationToken) =>
        StoreAsync(_aggregator.FlushAll(), context.NowUtc, cancellationToken);

    public void Dispose() => _source?.Dispose();

    private async Task StoreAsync(IReadOnlyList<MetricPoint> points, DateTime nowUtc, CancellationToken cancellationToken)
    {
        if (points.Count > 0)
        {
            await store.AppendAsync(BatchKinds.PerfCounters, nowUtc, new MetricsPayload(points),
                ContractsJsonContext.Default.MetricsPayload, cancellationToken).ConfigureAwait(false);
        }
    }
}
