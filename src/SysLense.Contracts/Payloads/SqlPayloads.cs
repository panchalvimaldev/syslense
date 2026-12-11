#pragma warning disable CS1573 // Positional parameters are self-describing; only non-obvious ones carry <param> docs.

namespace SysLense.Contracts.Payloads;

// SQL Server payloads (SPEC §5.3). Every payload names the instance by its configured name (e.g. "MSSQLSERVER",
// "SQLEXPRESS", "sql01"). Times are UTC. Statement text is redacted by the Agent before storage (SPEC §12):
// literals become placeholders and comments are removed.

/// <summary>Status of every SQL Server instance the agent monitors or found on the machine.</summary>
/// <param name="TimestampUtc">When the snapshot was taken.</param>
/// <param name="Instances">One entry per configured or discovered instance.</param>
public sealed record SqlStatusPayload(DateTime TimestampUtc, IReadOnlyList<SqlInstanceStatus> Instances);

/// <summary>Connection and permission status of one instance.</summary>
/// <param name="Instance">Instance name used in every SQL payload.</param>
/// <param name="Server">Connection target (e.g. <c>.\SQLEXPRESS</c>).</param>
/// <param name="Configured">False for instances found on the machine (auto-discovery) rather than configured.</param>
/// <param name="Connected">True if the last connection attempt succeeded.</param>
/// <param name="Authentication">"Windows" or "Sql".</param>
/// <param name="LoginName">The login the agent connects as (as SQL Server sees it).</param>
/// <param name="Version">Product version, e.g. 16.0.4135.4.</param>
/// <param name="Error">Last connection error, or null.</param>
/// <param name="MissingPermissions">Server permissions or msdb access the agent lacks (data that is skipped).</param>
/// <param name="DatabasesWithoutAccess">Databases the login cannot read (per-database user missing).</param>
public sealed record SqlInstanceStatus(
    string Instance,
    string Server,
    bool Configured,
    bool Connected,
    string Authentication,
    string? LoginName,
    string? Version,
    string? Error,
    IReadOnlyList<string> MissingPermissions,
    IReadOnlyList<string> DatabasesWithoutAccess);

/// <summary>Wait statistics accumulated over [<paramref name="FromUtc"/>, <paramref name="ToUtc"/>), benign waits excluded.</summary>
public sealed record SqlWaitsPayload(string Instance, DateTime FromUtc, DateTime ToUtc, IReadOnlyList<SqlWaitDelta> Waits);

/// <summary>Growth of one wait type over the interval.</summary>
/// <param name="WaitType">e.g. PAGEIOLATCH_SH.</param>
/// <param name="WaitMs">Total wait time, including signal time.</param>
/// <param name="SignalMs">Time waiting for a CPU after the resource was available.</param>
/// <param name="Tasks">Number of waits.</param>
public sealed record SqlWaitDelta(string WaitType, long WaitMs, long SignalMs, long Tasks);

/// <summary>Snapshots of long-running, blocked and blocking requests (sampled every 15 s, sent per minute).</summary>
public sealed record SqlRequestsPayload(string Instance, IReadOnlyList<SqlRequestSample> Requests);

/// <summary>One request (or an idle session that blocks others) at one sample time.</summary>
/// <param name="StatementText">The current statement, redacted and truncated.</param>
/// <param name="TextHash">16 hex chars of SHA-256 over the redacted statement (groups ad-hoc variants).</param>
/// <param name="IsHeadBlocker">Blocks others and is not blocked itself.</param>
public sealed record SqlRequestSample(
    DateTime TimestampUtc,
    int SessionId,
    string? Database,
    string Status,
    string? Command,
    string? WaitType,
    long WaitMs,
    int? BlockingSessionId,
    bool IsHeadBlocker,
    long CpuMs,
    long ElapsedMs,
    long LogicalReads,
    long Writes,
    int? Dop,
    long? GrantedMemoryKb,
    string? QueryHash,
    string? StatementText,
    string? TextHash,
    string? ObjectName,
    string? HostName,
    string? ProgramName,
    string? LoginName,
    int? OpenTransactions);

/// <summary>SQL Server memory configuration and use.</summary>
/// <param name="MaxServerMemoryMb">Configured <c>max server memory (MB)</c>; 2147483647 means unset.</param>
/// <param name="PhysicalMemoryInUseKb">Memory the SQL Server process uses (working set + locked pages).</param>
/// <param name="ProcessPhysicalMemoryLow">SQL Server has been told by Windows that memory is low.</param>
/// <param name="SystemMemoryState">e.g. "Available physical memory is high".</param>
public sealed record SqlMemoryPayload(
    string Instance,
    DateTime TimestampUtc,
    long? MaxServerMemoryMb,
    long? MinServerMemoryMb,
    long TotalServerMemoryKb,
    long TargetServerMemoryKb,
    long? PhysicalMemoryInUseKb,
    long? LockedPagesKb,
    bool? ProcessPhysicalMemoryLow,
    long? TotalPhysicalMemoryKb,
    long? AvailablePhysicalMemoryKb,
    string? SystemMemoryState,
    IReadOnlyList<SqlMemoryClerk> TopClerks);

/// <summary>A memory clerk (e.g. MEMORYCLERK_SQLBUFFERPOOL) and the memory it holds.</summary>
public sealed record SqlMemoryClerk(string Type, long PagesKb);

/// <summary>Query statistics over an interval.</summary>
/// <param name="Source">"querystore" (per database) or "plancache" (delta of sys.dm_exec_query_stats).</param>
public sealed record SqlQueriesPayload(string Instance, DateTime FromUtc, DateTime ToUtc, string Source, IReadOnlyList<SqlQueryStat> Queries);

/// <summary>Known query statistics sources.</summary>
public static class SqlQuerySources
{
    /// <summary>Query Store runtime statistics.</summary>
    public const string QueryStore = "querystore";

    /// <summary>Deltas of the plan cache (sys.dm_exec_query_stats).</summary>
    public const string PlanCache = "plancache";
}

/// <summary>Totals for one query (by query hash) over the interval. Times are milliseconds.</summary>
/// <param name="Text">Redacted statement text, truncated to 4,000 characters.</param>
public sealed record SqlQueryStat(
    string? Database,
    string QueryHash,
    string? PlanHash,
    string? Text,
    string? ObjectName,
    long Executions,
    double CpuMs,
    double DurationMs,
    double MaxDurationMs,
    long LogicalReads,
    long PhysicalReads,
    long LogicalWrites,
    long? QueryId);

/// <summary>Configuration snapshot (daily, and at agent start).</summary>
/// <param name="StartTimeUtc">When SQL Server last started (DMV counters reset then).</param>
/// <param name="Configurations">sys.configurations entries SysLense uses.</param>
public sealed record SqlConfigPayload(
    string Instance,
    DateTime TimestampUtc,
    string ServerName,
    string Version,
    string ProductLevel,
    string? ProductUpdateLevel,
    string Edition,
    int MajorVersion,
    DateTime StartTimeUtc,
    int CpuCount,
    long PhysicalMemoryKb,
    string? Collation,
    bool? IsClustered,
    bool? IsHadrEnabled,
    IReadOnlyList<SqlConfigValue> Configurations,
    IReadOnlyList<SqlDatabaseInfo> Databases,
    int TempdbDataFiles);

/// <summary>A sys.configurations value.</summary>
public sealed record SqlConfigValue(string Name, long Value, long ValueInUse);

/// <summary>One database and its settings.</summary>
/// <param name="QueryStoreState">Actual Query Store state (OFF, READ_ONLY, READ_WRITE, ERROR), or null if unknown.</param>
public sealed record SqlDatabaseInfo(
    int DatabaseId,
    string Name,
    string State,
    string RecoveryModel,
    int CompatibilityLevel,
    bool IsSystem,
    bool IsReadOnly,
    bool IsAutoShrinkOn,
    bool IsAutoCloseOn,
    string? PageVerify,
    string? QueryStoreState,
    DateTime CreatedUtc,
    IReadOnlyList<SqlFileInfo> Files);

/// <summary>A database file and its growth settings.</summary>
/// <param name="Type">ROWS or LOG.</param>
/// <param name="MaxSizeMb">Null when unlimited.</param>
/// <param name="GrowthMb">Fixed growth in MB, or null when growth is a percentage.</param>
/// <param name="GrowthPercent">Percentage growth, or null.</param>
public sealed record SqlFileInfo(string LogicalName, string Type, string PhysicalName, long SizeMb, long? MaxSizeMb, long? GrowthMb, int? GrowthPercent);

/// <summary>SQL Agent jobs: definitions (when changed, at least daily) and history coverage.</summary>
/// <param name="OldestHistoryUtc">Oldest row in msdb job history (shows how far back history reaches).</param>
public sealed record SqlJobsPayload(string Instance, DateTime TimestampUtc, DateTime? OldestHistoryUtc, long HistoryRows, IReadOnlyList<SqlJob> Jobs);

/// <summary>A SQL Agent job.</summary>
/// <param name="NotifyEmailOnFailure">Whether an operator is e-mailed when the job fails.</param>
public sealed record SqlJob(
    string JobId,
    string Name,
    bool Enabled,
    string? Owner,
    string? Category,
    string? Description,
    bool NotifyEmailOnFailure,
    DateTime? CreatedUtc,
    DateTime? ModifiedUtc,
    IReadOnlyList<SqlJobStep> Steps,
    IReadOnlyList<SqlJobSchedule> Schedules);

/// <summary>A job step. Commands have passwords masked and are truncated to 4,000 characters.</summary>
public sealed record SqlJobStep(int StepId, string Name, string Subsystem, string? Database, string? Command, string OnSuccess, string OnFailure);

/// <summary>A job schedule with a readable description (e.g. "Daily at 04:00").</summary>
public sealed record SqlJobSchedule(string Name, bool Enabled, string Description, DateTime? NextRunUtc);

/// <summary>New job history rows since the previous batch.</summary>
public sealed record SqlJobHistoryPayload(string Instance, IReadOnlyList<SqlJobRun> Runs);

/// <summary>A job outcome (step 0) or step outcome from msdb.dbo.sysjobhistory.</summary>
/// <param name="Status">Failed, Succeeded, Retry, Canceled or InProgress.</param>
/// <param name="Message">Truncated to 2,000 characters.</param>
public sealed record SqlJobRun(
    long HistoryId,
    string JobId,
    string JobName,
    int StepId,
    string StepName,
    DateTime StartUtc,
    long DurationSeconds,
    string Status,
    int? SqlMessageId,
    int? SqlSeverity,
    string? Message);

/// <summary>New backups since the previous batch (msdb.dbo.backupset).</summary>
public sealed record SqlBackupsPayload(string Instance, IReadOnlyList<SqlBackup> Backups);

/// <summary>A completed backup.</summary>
/// <param name="Type">Full, Differential, Log, File, FileDifferential, Partial or PartialDifferential.</param>
/// <param name="DeviceType">Disk, Tape, Virtual (third-party/VSS), Url, or null.</param>
public sealed record SqlBackup(
    long BackupSetId,
    string Database,
    string Type,
    DateTime StartUtc,
    DateTime FinishUtc,
    long SizeBytes,
    long? CompressedBytes,
    bool IsCopyOnly,
    bool IsSnapshot,
    string? DeviceType,
    string? RecoveryModel);

/// <summary>New SQL Server error log entries worth keeping (severity ≥ 16, I/O warnings, deadlocks, restarts…).</summary>
public sealed record SqlErrorLogPayload(string Instance, IReadOnlyList<SqlErrorLogEntry> Entries);

/// <summary>An error log entry. <paramref name="Category"/> is one of <see cref="SqlErrorLogCategories"/>.</summary>
public sealed record SqlErrorLogEntry(DateTime TimestampUtc, string Source, string Category, int? ErrorNumber, int? Severity, string Text);

/// <summary>Error log entry categories.</summary>
public static class SqlErrorLogCategories
{
    /// <summary>Error with severity ≥ 16.</summary>
    public const string Error = "error";

    /// <summary>I/O took longer than 15 s, or other I/O problems (823/824/825).</summary>
    public const string Io = "io";

    /// <summary>Deadlock reported in the log.</summary>
    public const string Deadlock = "deadlock";

    /// <summary>SQL Server started or stopped.</summary>
    public const string Restart = "restart";

    /// <summary>Memory pressure messages (e.g. a significant part of memory paged out).</summary>
    public const string Memory = "memory";

    /// <summary>Failed logins (counted, without user names).</summary>
    public const string LoginFailed = "login_failed";
}

/// <summary>Index usage, sizes and definitions of one database (daily), plus its missing-index suggestions.</summary>
/// <param name="SqlStartUtc">Usage counters are cumulative since this time.</param>
public sealed record SqlIndexesPayload(
    string Instance,
    string Database,
    DateTime TimestampUtc,
    DateTime SqlStartUtc,
    IReadOnlyList<SqlIndexInfo> Indexes,
    IReadOnlyList<SqlMissingIndex> MissingIndexes);

/// <summary>An index or heap (IndexId 0). Columns are comma-separated; descending keys end in " DESC".</summary>
/// <param name="Type">HEAP, CLUSTERED, NONCLUSTERED, XML, SPATIAL, CLUSTERED COLUMNSTORE, NONCLUSTERED COLUMNSTORE.</param>
/// <param name="LastUserReadUtc">Latest seek, scan or lookup since start, or null.</param>
public sealed record SqlIndexInfo(
    string Schema,
    string Table,
    int IndexId,
    string? Name,
    string Type,
    bool IsUnique,
    bool IsPrimaryKey,
    bool IsDisabled,
    string? Filter,
    string KeyColumns,
    string? IncludedColumns,
    long Rows,
    long SizeKb,
    long UserSeeks,
    long UserScans,
    long UserLookups,
    long UserUpdates,
    DateTime? LastUserReadUtc,
    DateTime? LastUserUpdateUtc);

/// <summary>A missing-index suggestion from the optimizer (since SQL Server start).</summary>
public sealed record SqlMissingIndex(
    string Schema,
    string Table,
    string? EqualityColumns,
    string? InequalityColumns,
    string? IncludedColumns,
    long UserSeeks,
    long UserScans,
    double AvgTotalUserCost,
    double AvgUserImpactPct,
    DateTime? LastUserSeekUtc);

/// <summary>Fragmentation (weekly, off-peak) of large indexes, and forwarded records of heaps under a size cap.</summary>
/// <remarks>Indexes are scanned in LIMITED mode; heaps in SAMPLED or DETAILED mode (see each row).</remarks>
public sealed record SqlFragmentationPayload(string Instance, string Database, DateTime TimestampUtc, IReadOnlyList<SqlFragmentation> Rows);

/// <summary>Physical stats of one index partition.</summary>
public sealed record SqlFragmentation(
    string Schema,
    string Table,
    int IndexId,
    string? IndexName,
    int PartitionNumber,
    string Mode,
    double AvgFragmentationPct,
    long PageCount,
    long? RecordCount,
    long? ForwardedRecords);

/// <summary>
/// Payload of <see cref="BatchKinds.SqlCommandLog"/>: index and statistics maintenance, integrity checks and backups
/// logged by Ola Hallengren's Maintenance Solution in <c>dbo.CommandLog</c> (SPEC §5 <c>sql_index_maintenance</c>).
/// </summary>
/// <param name="Database">The database holding <c>dbo.CommandLog</c>.</param>
public sealed record SqlCommandLogPayload(string Instance, string Database, IReadOnlyList<SqlMaintenanceCommand> Commands);

/// <summary>One logged maintenance command. Times are UTC.</summary>
/// <param name="Id">The <c>ID</c> column (the cursor).</param>
/// <param name="CommandType">E.g. ALTER_INDEX, UPDATE_STATISTICS, DBCC_CHECKDB, BACKUP_DATABASE.</param>
/// <param name="Operation">For ALTER_INDEX: REBUILD or REORGANIZE, taken from the command; otherwise null.</param>
/// <param name="EndUtc">Null while the command runs (or if it was interrupted).</param>
/// <param name="PageCount">From <c>ExtendedInfo</c>, for index commands.</param>
/// <param name="FragmentationPct">From <c>ExtendedInfo</c>, for index commands.</param>
public sealed record SqlMaintenanceCommand(
    long Id,
    string? DatabaseName,
    string? SchemaName,
    string? ObjectName,
    string? IndexName,
    string CommandType,
    string? Operation,
    DateTime StartUtc,
    DateTime? EndUtc,
    int? ErrorNumber,
    string? ErrorMessage,
    long? PageCount,
    double? FragmentationPct);
