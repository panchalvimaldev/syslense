namespace SysLense.Server.Storage;

/// <summary>Persisted pull state of one agent.</summary>
internal sealed record AgentStateRow(
    string AgentId,
    long Cursor,
    DateTime? LastAttemptUtc,
    DateTime? LastSuccessUtc,
    string? LastError,
    int ConsecutiveFailures,
    string? MachineName,
    string? TimeZoneId,
    string? AgentVersion,
    double? ClockSkewSeconds,
    string? HealthJson,
    DateTime? HealthUtc,
    long BatchesIngested);

/// <summary>Outcome of ingesting one page.</summary>
internal sealed record IngestResult(int Ingested, int Skipped, int Unknown, int Invalid, long CursorAfter);

/// <summary>Something notable that happened while ingesting (gap, agent reset, invalid payload…).</summary>
internal sealed record IngestEvent(string AgentId, DateTime TimestampUtc, string Kind, string Detail);

/// <summary>Rows removed by a retention pass.</summary>
internal sealed record RetentionResult(long Metrics, long RawSamples, long Snapshots, long UnknownBatches, long Events);

/// <summary>Outcome of the size cap: whole days deleted, space used afterwards, and whether it is still over the cap (only the protected recent days left).</summary>
internal sealed record SizeCapResult(int DaysRemoved, long UsedBytes, bool StillOver);

/// <summary>Known ingest event kinds.</summary>
internal static class IngestEventKinds
{
    /// <summary>The agent pruned batches before they were pulled.</summary>
    public const string Gap = "gap";

    /// <summary>The agent's buffer was recreated (its latest cursor is below ours); cursor reset to 0.</summary>
    public const string AgentReset = "agent_reset";

    /// <summary>A batch of a known kind had an unreadable payload; stored raw.</summary>
    public const string InvalidPayload = "invalid_payload";

    /// <summary>First pull started after the agent had already pruned older data.</summary>
    public const string InitialBackfill = "initial_backfill";
}
