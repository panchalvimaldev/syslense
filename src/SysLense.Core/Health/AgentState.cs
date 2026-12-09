namespace SysLense.Core.Health;

/// <summary>Connection state of a monitored agent as seen by the Server.</summary>
public enum AgentConnectionState
{
    /// <summary>Disabled in configuration.</summary>
    Disabled,
    /// <summary>Configured but never pulled successfully and no error yet.</summary>
    Pending,
    /// <summary>Last pull succeeded recently.</summary>
    Online,
    /// <summary>Last success is older than expected but not by much.</summary>
    Stale,
    /// <summary>No successful pull for a long time.</summary>
    Offline,
    /// <summary>The most recent attempt failed.</summary>
    Error,
}

/// <summary>Inputs needed to judge an agent's state.</summary>
/// <param name="Enabled">Whether the agent is enabled.</param>
/// <param name="PullInterval">Configured pull interval.</param>
/// <param name="LastAttemptUtc">Last pull attempt.</param>
/// <param name="LastSuccessUtc">Last successful pull.</param>
/// <param name="LastError">Error of the last attempt, if it failed.</param>
/// <param name="ClockSkew">Agent clock minus Server clock at the last health read.</param>
/// <param name="DegradedCollectors">Collectors reporting Degraded.</param>
/// <param name="FailedCollectors">Collectors reporting Failed.</param>
/// <param name="StorageUsedFraction">Agent buffer used / cap.</param>
public sealed record AgentStateInput(
    bool Enabled,
    TimeSpan PullInterval,
    DateTime? LastAttemptUtc,
    DateTime? LastSuccessUtc,
    string? LastError,
    TimeSpan? ClockSkew,
    IReadOnlyList<string> DegradedCollectors,
    IReadOnlyList<string> FailedCollectors,
    double? StorageUsedFraction);

/// <summary>Evaluated state plus human-readable warnings.</summary>
public sealed record AgentStateResult(AgentConnectionState State, IReadOnlyList<string> Warnings);

/// <summary>Deterministic evaluation of agent state for the Overview page.</summary>
public static class AgentStateEvaluator
{
    /// <summary>Online while the last success is within this many pull intervals.</summary>
    public const double OnlineIntervals = 2.5;

    /// <summary>Stale (not yet Offline) while within this many pull intervals.</summary>
    public const double StaleIntervals = 10;

    /// <summary>Clock skew above which a warning is raised.</summary>
    public static readonly TimeSpan MaxClockSkew = TimeSpan.FromMinutes(1);

    /// <summary>Evaluates <paramref name="input"/> at <paramref name="nowUtc"/>.</summary>
    public static AgentStateResult Evaluate(AgentStateInput input, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(input);
        var warnings = new List<string>();

        if (input.ClockSkew is { } skew && skew.Duration() > MaxClockSkew)
        {
            warnings.Add($"Agent clock differs from this server by {FormatSkew(skew)}; timestamps may not line up.");
        }

        foreach (var c in input.FailedCollectors)
        {
            warnings.Add($"Collector {c} is failing.");
        }

        foreach (var c in input.DegradedCollectors)
        {
            warnings.Add($"Collector {c} is degraded.");
        }

        if (input.StorageUsedFraction is > 0.8)
        {
            warnings.Add("Agent buffer is over 80% of its size cap; oldest data will be pruned before it is pulled if pulls stop.");
        }

        AgentConnectionState state;
        if (!input.Enabled)
        {
            state = AgentConnectionState.Disabled;
        }
        else if (input.LastError is not null && (input.LastSuccessUtc is null || input.LastAttemptUtc > input.LastSuccessUtc))
        {
            state = AgentConnectionState.Error;
        }
        else if (input.LastSuccessUtc is not { } success)
        {
            state = AgentConnectionState.Pending;
        }
        else
        {
            var age = nowUtc - success;
            state = age <= input.PullInterval * OnlineIntervals ? AgentConnectionState.Online
                : age <= input.PullInterval * StaleIntervals ? AgentConnectionState.Stale
                : AgentConnectionState.Offline;
        }

        return new AgentStateResult(state, warnings);
    }

    private static string FormatSkew(TimeSpan skew) =>
        Formatting.Units.Duration(skew.Duration()) + (skew > TimeSpan.Zero ? " (agent ahead)" : " (agent behind)");
}
