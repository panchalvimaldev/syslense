using SysLense.Contracts.Payloads;

namespace SysLense.Agent.Collection;

/// <summary>
/// Aggregates raw samples into per-minute avg/min/max (and optional exact sums) per metric and instance.
/// Not thread-safe: each collector owns one instance and calls it from its own loop.
/// </summary>
internal sealed class MinuteAggregator
{
    private readonly Dictionary<Key, Accumulator> _buckets = [];

    /// <summary>Number of open (not yet flushed) buckets.</summary>
    public int OpenBuckets => _buckets.Count;

    /// <summary>Adds one sample. NaN and infinite values are ignored.</summary>
    /// <param name="metric">Metric name.</param>
    /// <param name="instance">Instance or null.</param>
    /// <param name="timestampUtc">Sample time (UTC).</param>
    /// <param name="value">Sampled value (rate or gauge).</param>
    /// <param name="amount">Optional exact quantity (e.g. bytes in the sample interval) summed into <see cref="MetricPoint.Sum"/>.</param>
    public void Add(string metric, string? instance, DateTime timestampUtc, double value, double? amount = null)
    {
        if (!double.IsFinite(value) || (amount is { } a && !double.IsFinite(a)))
        {
            return;
        }

        var key = new Key(FloorToMinute(timestampUtc), metric, instance);
        if (!_buckets.TryGetValue(key, out var acc))
        {
            acc = new Accumulator();
            _buckets[key] = acc;
        }

        acc.Add(value, amount);
    }

    /// <summary>Returns and removes every bucket whose minute started before the minute containing <paramref name="nowUtc"/>.</summary>
    public IReadOnlyList<MetricPoint> FlushCompleted(DateTime nowUtc) => Flush(FloorToMinute(nowUtc));

    /// <summary>Returns and removes all buckets, including the current (partial) minute.</summary>
    public IReadOnlyList<MetricPoint> FlushAll() => Flush(DateTime.MaxValue);

    /// <summary>Truncates a timestamp to the start of its minute, as UTC.</summary>
    public static DateTime FloorToMinute(DateTime timestampUtc)
    {
        var utc = timestampUtc.Kind == DateTimeKind.Local ? timestampUtc.ToUniversalTime() : timestampUtc;
        return new DateTime(utc.Ticks - (utc.Ticks % TimeSpan.TicksPerMinute), DateTimeKind.Utc);
    }

    private List<MetricPoint> Flush(DateTime beforeMinuteUtc)
    {
        var done = _buckets.Where(kv => kv.Key.MinuteUtc < beforeMinuteUtc)
            .OrderBy(kv => kv.Key.MinuteUtc)
            .ThenBy(kv => kv.Key.Metric, StringComparer.Ordinal)
            .ThenBy(kv => kv.Key.Instance, StringComparer.Ordinal)
            .ToList();

        var points = new List<MetricPoint>(done.Count);
        foreach (var (key, acc) in done)
        {
            _buckets.Remove(key);
            points.Add(new MetricPoint(key.Metric, key.Instance, key.MinuteUtc, acc.Sum / acc.Count, acc.Min, acc.Max,
                acc.Count, acc.AmountSum));
        }

        return points;
    }

    private readonly record struct Key(DateTime MinuteUtc, string Metric, string? Instance);

    private sealed class Accumulator
    {
        public double Sum { get; private set; }
        public double Min { get; private set; } = double.MaxValue;
        public double Max { get; private set; } = double.MinValue;
        public int Count { get; private set; }
        public double? AmountSum { get; private set; }

        public void Add(double value, double? amount)
        {
            Sum += value;
            Min = Math.Min(Min, value);
            Max = Math.Max(Max, value);
            Count++;
            if (amount is { } a)
            {
                AmountSum = (AmountSum ?? 0) + a;
            }
        }
    }
}
