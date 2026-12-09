namespace SysLense.Core.Health;

/// <summary>Delay before retrying a failed periodic operation: exponential from its interval, capped.</summary>
public static class RetryPolicy
{
    /// <summary>Default cap on the retry delay.</summary>
    public static readonly TimeSpan DefaultCap = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Delay after <paramref name="consecutiveFailures"/> failures: the interval for the first failure, then doubling,
    /// never more than <paramref name="cap"/> (default 15 minutes) unless the interval itself is longer.
    /// </summary>
    public static TimeSpan Delay(TimeSpan interval, int consecutiveFailures, TimeSpan? cap = null)
    {
        if (consecutiveFailures <= 0)
        {
            return interval;
        }

        var limit = cap ?? DefaultCap;
        if (interval > limit)
        {
            limit = interval;
        }

        var factor = Math.Pow(2, Math.Min(consecutiveFailures - 1, 30));
        var ticks = interval.Ticks * factor;
        return ticks >= limit.Ticks ? limit : TimeSpan.FromTicks((long)ticks);
    }
}
