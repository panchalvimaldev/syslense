namespace SysLense.Agent.Collection;

/// <summary>How a delta between two readings of a cumulative counter was derived.</summary>
internal enum DeltaKind
{
    /// <summary>Counter increased normally.</summary>
    Normal,
    /// <summary>A 32-bit counter wrapped past 2^32.</summary>
    Wrapped32,
    /// <summary>The counter went backwards (adapter reset, driver reload, reboot): the new value is the delta.</summary>
    Reset,
}

/// <summary>Difference between two consecutive readings of a cumulative counter.</summary>
internal readonly record struct CounterDelta(ulong Delta, double Seconds, DeltaKind Kind);

/// <summary>
/// Turns cumulative counters (e.g. adapter byte totals) into exact per-interval deltas, handling resets and
/// 32-bit wrap-around. Not thread-safe.
/// </summary>
internal sealed class CumulativeDeltaTracker
{
    /// <summary>Upper bound used to judge whether a 32-bit wrap is plausible: 100 Gbit/s.</summary>
    internal const double MaxPlausibleBytesPerSecond = 12.5e9;

    private const ulong HalfOf32Bit = 0x8000_0000UL;

    private readonly Dictionary<string, (ulong Value, DateTime TimeUtc)> _last = new(StringComparer.Ordinal);

    /// <summary>
    /// Records a reading. Returns null on the first reading of a key or if time did not advance;
    /// otherwise the delta since the previous reading.
    /// </summary>
    public CounterDelta? Update(string key, ulong value, DateTime timeUtc)
    {
        if (!_last.TryGetValue(key, out var previous))
        {
            _last[key] = (value, timeUtc);
            return null;
        }

        var seconds = (timeUtc - previous.TimeUtc).TotalSeconds;
        if (seconds <= 0)
        {
            // Clock went backwards or duplicate tick: re-baseline without producing a delta.
            _last[key] = (value, timeUtc);
            return null;
        }

        _last[key] = (value, timeUtc);
        return Compute(previous.Value, value, seconds);
    }

    /// <summary>Forgets keys that are no longer present (e.g. removed adapters) so they re-baseline if they return.</summary>
    public void RetainOnly(IReadOnlySet<string> keys)
    {
        foreach (var stale in _last.Keys.Where(k => !keys.Contains(k)).ToList())
        {
            _last.Remove(stale);
        }
    }

    /// <summary>Computes the delta between two readings taken <paramref name="seconds"/> apart.</summary>
    internal static CounterDelta Compute(ulong previous, ulong current, double seconds)
    {
        if (current >= previous)
        {
            return new CounterDelta(current - previous, seconds, DeltaKind.Normal);
        }

        // Went backwards. A 32-bit counter that was in its upper half and is now in its lower half, with a
        // plausible implied throughput, is treated as a wrap; anything else is a reset.
        if (previous is >= HalfOf32Bit and <= uint.MaxValue && current < HalfOf32Bit)
        {
            var wrapped = uint.MaxValue - previous + current + 1;
            if (wrapped <= MaxPlausibleBytesPerSecond * seconds)
            {
                return new CounterDelta(wrapped, seconds, DeltaKind.Wrapped32);
            }
        }

        return new CounterDelta(current, seconds, DeltaKind.Reset);
    }
}
