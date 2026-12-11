namespace SysLense.Contracts;

/// <summary>Kinds of batches produced by the Agent. A kind identifies the payload type of a batch.</summary>
public static class BatchKinds
{
    /// <summary>Per-minute aggregates of Windows performance counters (<see cref="Payloads.MetricsPayload"/>).</summary>
    public const string PerfCounters = "perf.counters";

    /// <summary>Per-minute network totals and rates per adapter (<see cref="Payloads.MetricsPayload"/>).</summary>
    public const string PerfNetwork = "perf.network";

    /// <summary>Top processes by CPU and private memory (<see cref="Payloads.ProcessesPayload"/>).</summary>
    public const string PerfProcesses = "perf.processes";

    /// <summary>Logical disk free space (<see cref="Payloads.DiskSpacePayload"/>).</summary>
    public const string PerfDiskSpace = "perf.diskspace";

    /// <summary>Hardware / OS snapshot (<see cref="Payloads.HostSnapshotPayload"/>).</summary>
    public const string HostSnapshot = "host.snapshot";

    /// <summary>Per-minute IIS request aggregates per site and normalised URL (<see cref="Payloads.IisRequestsPayload"/>).</summary>
    public const string IisRequests = "iis.requests";

    /// <summary>Per-minute activity of the busiest IIS clients (<see cref="Payloads.IisClientsPayload"/>).</summary>
    public const string IisClients = "iis.clients";

    /// <summary>Raw IIS request samples: slowest, 5xx and over-threshold (<see cref="Payloads.IisSamplesPayload"/>).</summary>
    public const string IisSamples = "iis.samples";

    /// <summary>IIS sites, logging configuration and tail status (<see cref="Payloads.IisSitesPayload"/>).</summary>
    public const string IisSites = "iis.sites";

    /// <summary>Per-minute SQL Server performance counters (<see cref="Payloads.MetricsPayload"/>, instance = SQL instance).</summary>
    public const string SqlCounters = "sql.counters";

    /// <summary>Per-minute wait statistics deltas (<see cref="Payloads.SqlWaitsPayload"/>).</summary>
    public const string SqlWaits = "sql.waits";

    /// <summary>Long-running, blocked and blocking requests (<see cref="Payloads.SqlRequestsPayload"/>).</summary>
    public const string SqlRequests = "sql.requests";

    /// <summary>Memory configuration, use and top clerks (<see cref="Payloads.SqlMemoryPayload"/>).</summary>
    public const string SqlMemory = "sql.memory";

    /// <summary>Top queries from Query Store or plan cache deltas (<see cref="Payloads.SqlQueriesPayload"/>).</summary>
    public const string SqlQueries = "sql.queries";

    /// <summary>Configuration snapshot (<see cref="Payloads.SqlConfigPayload"/>).</summary>
    public const string SqlConfig = "sql.config";

    /// <summary>SQL Agent job definitions (<see cref="Payloads.SqlJobsPayload"/>).</summary>
    public const string SqlJobs = "sql.jobs";

    /// <summary>New SQL Agent job history rows (<see cref="Payloads.SqlJobHistoryPayload"/>).</summary>
    public const string SqlJobHistory = "sql.jobhistory";

    /// <summary>New backups (<see cref="Payloads.SqlBackupsPayload"/>).</summary>
    public const string SqlBackups = "sql.backups";

    /// <summary>New notable error log entries (<see cref="Payloads.SqlErrorLogPayload"/>).</summary>
    public const string SqlErrorLog = "sql.errorlog";

    /// <summary>New rows of Ola Hallengren's <c>dbo.CommandLog</c>, when present (<see cref="Payloads.SqlCommandLogPayload"/>).</summary>
    public const string SqlCommandLog = "sql.commandlog";

    /// <summary>Index usage and definitions of one database (<see cref="Payloads.SqlIndexesPayload"/>).</summary>
    public const string SqlIndexes = "sql.indexes";

    /// <summary>Index fragmentation and heap forwarded records of one database (<see cref="Payloads.SqlFragmentationPayload"/>).</summary>
    public const string SqlFragmentation = "sql.fragmentation";

    /// <summary>Connection and permission status of SQL Server instances (<see cref="Payloads.SqlStatusPayload"/>).</summary>
    public const string SqlStatus = "sql.status";

    /// <summary>New Windows events (<see cref="Payloads.WindowsEventsPayload"/>).</summary>
    public const string WindowsEvents = "events.windows";

    /// <summary>Notable custom application log entries (<see cref="Payloads.AppLogEntriesPayload"/>).</summary>
    public const string AppLogEntries = "applog.entries";

    /// <summary>Per-minute custom application log counts (<see cref="Payloads.AppLogMinutesPayload"/>).</summary>
    public const string AppLogMinutes = "applog.minutes";

    /// <summary>Custom log sources and their status (<see cref="Payloads.AppLogSourcesPayload"/>).</summary>
    public const string AppLogSources = "applog.sources";

    /// <summary>Scheduled task definitions and last results (<see cref="Payloads.ScheduledTasksPayload"/>).</summary>
    public const string ScheduledTasks = "tasks.scheduled";

    /// <summary>Observed scheduled task runs (<see cref="Payloads.ScheduledTaskRunsPayload"/>).</summary>
    public const string ScheduledTaskRuns = "tasks.runs";

    /// <summary>All kinds known to this contract version.</summary>
    public static IReadOnlyList<string> All { get; } =
        [PerfCounters, PerfNetwork, PerfProcesses, PerfDiskSpace, HostSnapshot, IisRequests, IisClients, IisSamples, IisSites,
        SqlCounters, SqlWaits, SqlRequests, SqlMemory, SqlQueries, SqlConfig, SqlJobs, SqlJobHistory, SqlBackups, SqlErrorLog, SqlCommandLog,
        SqlIndexes, SqlFragmentation, SqlStatus, WindowsEvents, AppLogEntries, AppLogMinutes, AppLogSources, ScheduledTasks, ScheduledTaskRuns];

    /// <summary>
    /// True if <paramref name="kind"/> is syntactically valid (lower-case letters, digits, '.', '-', '_'; 1â€“64 chars).
    /// Unknown but well-formed kinds are allowed so newer servers can ask older agents.
    /// </summary>
    public static bool IsWellFormed(string? kind)
    {
        if (string.IsNullOrEmpty(kind) || kind.Length > 64)
        {
            return false;
        }

        foreach (var c in kind)
        {
            if (c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '.' or '-' or '_'))
            {
                return false;
            }
        }

        return true;
    }
}
