namespace SysLense.Contracts.Api;

/// <summary>State of one collector.</summary>
public enum CollectorStatus
{
    /// <summary>Disabled in configuration.</summary>
    Disabled,
    /// <summary>Enabled but has not completed a run yet.</summary>
    Starting,
    /// <summary>Last run succeeded fully.</summary>
    Ok,
    /// <summary>Last run succeeded but some data was unavailable (missing counter, access denied…).</summary>
    Degraded,
    /// <summary>Last run failed; the collector will retry with back-off.</summary>
    Failed,
}

/// <summary>Health of one collector.</summary>
/// <param name="Name">Collector name.</param>
/// <param name="Status">Current status.</param>
/// <param name="LastRunUtc">Last run (success or failure), UTC.</param>
/// <param name="LastSuccessUtc">Last successful run, UTC.</param>
/// <param name="ConsecutiveFailures">Failures since the last success.</param>
/// <param name="Message">Last error or degradation reason; null when OK.</param>
public sealed record CollectorHealth(
    string Name,
    CollectorStatus Status,
    DateTime? LastRunUtc,
    DateTime? LastSuccessUtc,
    int ConsecutiveFailures,
    string? Message);

/// <summary>Health of the local SQLite buffer.</summary>
/// <param name="Ok">False if the store could not be opened or written.</param>
/// <param name="SizeBytes">Bytes in use by the database (excluding free pages).</param>
/// <param name="MaxSizeBytes">Configured hard cap.</param>
/// <param name="RetentionDays">Configured retention.</param>
/// <param name="BatchCount">Stored batches.</param>
/// <param name="OldestCursor">Oldest stored cursor (0 if empty).</param>
/// <param name="LatestCursor">Latest assigned cursor (0 if none).</param>
/// <param name="OldestBatchUtc">Creation time of the oldest stored batch.</param>
/// <param name="Message">Last storage error, if any.</param>
public sealed record StorageHealth(
    bool Ok,
    long SizeBytes,
    long MaxSizeBytes,
    int RetentionDays,
    long BatchCount,
    long OldestCursor,
    long LatestCursor,
    DateTime? OldestBatchUtc,
    string? Message);

/// <summary>Response of <c>GET /v1/health</c>.</summary>
/// <param name="AgentVersion">Agent version.</param>
/// <param name="ContractVersion">Contract version, see <see cref="Contracts.ContractVersion"/>.</param>
/// <param name="MachineName">Machine name.</param>
/// <param name="TimeZoneId">Server time zone id.</param>
/// <param name="StartedUtc">Agent process start, UTC.</param>
/// <param name="NowUtc">Agent clock, UTC (lets the Server detect clock skew).</param>
/// <param name="Collectors">Collector health.</param>
/// <param name="Storage">Storage health.</param>
/// <param name="Footprint">Agent footprint averaged since start.</param>
public sealed record AgentHealth(
    string AgentVersion,
    int ContractVersion,
    string MachineName,
    string TimeZoneId,
    DateTime StartedUtc,
    DateTime NowUtc,
    IReadOnlyList<CollectorHealth> Collectors,
    StorageHealth Storage,
    Payloads.AgentFootprint Footprint);
