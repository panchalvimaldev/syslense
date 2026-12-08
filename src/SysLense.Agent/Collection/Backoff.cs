namespace SysLense.Agent.Collection;

/// <summary>Retry delay after collector failures: exponential from the collector interval, capped.</summary>
internal static class Backoff
{
    /// <summary>Longest delay for collectors whose interval is shorter than this.</summary>
    internal static readonly TimeSpan Cap = TimeSpan.FromMinutes(5);

    /// <summary>Delay before the next attempt after <paramref name="consecutiveFailures"/> failures.</summary>
    public static TimeSpan Compute(TimeSpan interval, int consecutiveFailures)
    {
        if (consecutiveFailures <= 0)
        {
            return interval;
        }

        var cap = interval > Cap ? interval : Cap;
        var exponent = Math.Min(consecutiveFailures - 1, 20);
        var delayTicks = interval.Ticks * Math.Pow(2, exponent);
        return delayTicks >= cap.Ticks ? cap : TimeSpan.FromTicks((long)delayTicks);
    }
}
