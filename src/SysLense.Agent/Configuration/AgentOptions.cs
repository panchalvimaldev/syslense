using SysLense.Core.Logs;

namespace SysLense.Agent.Configuration;

/// <summary>Agent configuration (section <c>SysLense</c> of appsettings.json / %ProgramData%\SysLense\agent.json).</summary>
internal sealed class AgentOptions
{
    public const string SectionName = "SysLense";

    /// <summary>Data folder; default %ProgramData%\SysLense. Relative paths are resolved against the exe folder.</summary>
    public string? DataDirectory { get; set; }

    public StorageOptions Storage { get; set; } = new();

    public ApiOptions Api { get; set; } = new();

    public CollectorsOptions Collectors { get; set; } = new();
}

internal sealed class StorageOptions
{
    public int RetentionDays { get; set; } = 14;

    public long MaxSizeMb { get; set; } = 2048;

    public int MaintenanceIntervalMinutes { get; set; } = 10;
}

internal sealed class ApiOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>Loopback address to bind: only the App on the same server reads the API (SPEC §2).</summary>
    public string BindAddress { get; set; } = "127.0.0.1";

    public int Port { get; set; } = Contracts.LocalAgentLink.DefaultPort;

    /// <summary>Thumbprint of the server certificate in LocalMachine\My (created by <c>syslense-agent install</c>).</summary>
    public string? CertificateThumbprint { get; set; }

    /// <summary>Development only: use an in-memory self-signed certificate when no thumbprint is configured.</summary>
    public bool AllowEphemeralCertificate { get; set; }

    /// <summary>Hex SHA-256 of the API key. Only the hash is stored on the Agent.</summary>
    public string? ApiKeySha256 { get; set; }

    /// <summary>
    /// The API key protected with DPAPI (LocalMachine) for the App on this server, which reads it from agent.json.
    /// Written by <c>install</c> and <c>api-key</c>; the Agent itself only checks <see cref="ApiKeySha256"/>.
    /// </summary>
    public string? LocalApiKeyProtected { get; set; }

    public int RequestsPerMinute { get; set; } = 120;

    public int DefaultPageSize { get; set; } = 500;

    public int MaxPageSize { get; set; } = 5000;
}

internal class CollectorOptions
{
    public bool Enabled { get; set; } = true;

    public int IntervalSeconds { get; set; }
}

internal sealed class ProcessesCollectorOptions : CollectorOptions
{
    public int Top { get; set; } = 10;
}

internal sealed class CollectorsOptions
{
    public CollectorOptions Counters { get; set; } = new() { IntervalSeconds = 5 };

    public CollectorOptions Network { get; set; } = new() { IntervalSeconds = 5 };

    public ProcessesCollectorOptions Processes { get; set; } = new() { IntervalSeconds = 60 };

    public CollectorOptions DiskSpace { get; set; } = new() { IntervalSeconds = 900 };

    public CollectorOptions HostSnapshot { get; set; } = new() { IntervalSeconds = 3600 };

    public IisCollectorOptions Iis { get; set; } = new() { IntervalSeconds = 30 };

    public SqlCollectorOptions Sql { get; set; } = new() { IntervalSeconds = 15 };

    public EventLogCollectorOptions EventLog { get; set; } = new() { IntervalSeconds = 30 };

    public AppLogCollectorOptions AppLogs { get; set; } = new() { IntervalSeconds = 30 };

    public ScheduledTasksCollectorOptions ScheduledTasks { get; set; } = new() { IntervalSeconds = 60 };
}

/// <summary>Windows Event Log collector (SPEC §5.4).</summary>
internal sealed class EventLogCollectorOptions : CollectorOptions
{
    /// <summary>Channels read when <see cref="Channels"/> is empty.</summary>
    public static readonly IReadOnlyList<string> DefaultChannels = ["System", "Application"];

    /// <summary>Channels to read; empty means System and Application.</summary>
    public IList<string> Channels { get; } = [];

    /// <summary>On first start (or after a log was cleared), read this much existing history.</summary>
    public int BackfillHours { get; set; } = 24;

    /// <summary>Events read per channel per run; a backlog is worked off over several runs.</summary>
    public int MaxEventsPerRun { get; set; } = 2000;

    public int MaxMessageLength { get; set; } = 2000;

    /// <summary>Extra regular expressions whose matches are replaced with *** in messages (SPEC §12).</summary>
    public IList<string> Redact { get; } = [];

    /// <summary>Replace e-mail addresses in messages with ***.</summary>
    public bool MaskEmails { get; set; } = true;

    public IReadOnlyList<string> EffectiveChannels => Channels.Count > 0 ? [.. Channels] : DefaultChannels;
}

/// <summary>Custom application log collector (SPEC §5.5).</summary>
internal sealed class AppLogCollectorOptions : CollectorOptions
{
    public IList<AppLogSourceOptions> Sources { get; } = [];

    /// <summary>On first discovery of a source, read this much existing history.</summary>
    public int BackfillHours { get; set; } = 24;

    /// <summary>Lines read per run across all sources; a backlog is worked off over several runs.</summary>
    public int MaxLinesPerRun { get; set; } = 100_000;

    /// <summary>Most recently written files followed per source.</summary>
    public int MaxFilesPerSource { get; set; } = 20;

    /// <summary>Notable entries sent per source and minute; the rest are only counted (<c>Dropped</c>).</summary>
    public int MaxEntriesPerMinute { get; set; } = 300;

    /// <summary>Continuation lines (stack traces) kept per entry.</summary>
    public int MaxLinesPerEntry { get; set; } = 200;

    public int MaxMessageLength { get; set; } = 4000;

    /// <summary>Regular expressions applied to every source's messages (matches become ***).</summary>
    public IList<string> Redact { get; } = [];

    public bool MaskEmails { get; set; } = true;

    /// <summary>How often the sources status is re-sent when unchanged.</summary>
    public int StatusIntervalMinutes { get; set; } = 60;
}

/// <summary>Scheduled task collector (SPEC §5.6).</summary>
internal sealed class ScheduledTasksCollectorOptions : CollectorOptions
{
    /// <summary>Also include tasks under <c>\Microsoft\</c> (hundreds of built-in tasks; off by default).</summary>
    public bool IncludeMicrosoft { get; set; }

    /// <summary>Folders to skip (e.g. <c>\Mozilla</c>), besides <c>\Microsoft</c>.</summary>
    public IList<string> ExcludeFolders { get; } = [];

    /// <summary>How often the task list is re-sent when unchanged.</summary>
    public int SnapshotIntervalMinutes { get; set; } = 60;
}

/// <summary>IIS log collector (SPEC §5.2). Redaction defaults follow SPEC §12.</summary>
internal sealed class IisCollectorOptions : CollectorOptions
{
    /// <summary>applicationHost.config location (environment variables are expanded).</summary>
    public string ConfigPath { get; set; } = Iis.IisConfigReader.DefaultConfigPath;

    /// <summary>On first discovery of a site, read this much existing log history.</summary>
    public int BackfillHours { get; set; } = 24;

    /// <summary>Wait this long after a minute ends before emitting it, unless a later minute was already seen.</summary>
    public int FlushDelaySeconds { get; set; } = 120;

    /// <summary>Lines parsed per run across all sites; a backlog is worked off over several runs (keeps CPU flat).</summary>
    public int MaxLinesPerRun { get; set; } = 200_000;

    public int SlowRequestMs { get; set; } = 5000;

    public int SlowestPerMinute { get; set; } = 5;

    public int MaxErrorSamplesPerMinute { get; set; } = 100;

    public int MaxSlowSamplesPerMinute { get; set; } = 200;

    /// <summary>Distinct URLs kept per site-minute (by total time); the rest are folded into <c>{other}</c>.</summary>
    public int MaxUrlsPerMinute { get; set; } = 200;

    public int MaxClientsPerMinute { get; set; } = 50;

    /// <summary>Replace client IPs with a salted hash (SPEC §12). Off by default: blocking a scanner needs its IP.</summary>
    public bool HashClientIps { get; set; }

    /// <summary>Keep <c>cs-username</c> in samples. Off by default (SPEC §12).</summary>
    public bool IncludeUserNames { get; set; }

    /// <summary>Query-string keys kept (with values) in samples; all others are dropped. Empty by default.</summary>
    public IList<string> QueryStringAllowList { get; } = [];

    /// <summary>How often the sites/configuration snapshot is re-sent when unchanged.</summary>
    public int SitesIntervalMinutes { get; set; } = 60;
}

/// <summary>
/// SQL Server collectors (SPEC §5.3). <see cref="CollectorOptions.IntervalSeconds"/> is the activity cadence
/// (counters, waits, running requests). Everything is read-only.
/// </summary>
internal sealed class SqlCollectorOptions : CollectorOptions
{
    /// <summary>Monitor SQL Server instances installed on this machine (found in the registry) without configuration.</summary>
    public bool AutoDiscover { get; set; } = true;

    /// <summary>Explicitly configured instances (local or remote). They take precedence over discovered ones of the same name.</summary>
    public IList<SqlInstanceOptions> Instances { get; } = [];

    /// <summary>Running requests at least this old are sampled (blocked and blocking ones always are).</summary>
    public int LongRunningMs { get; set; } = 500;

    public int MemoryMinutes { get; set; } = 5;

    /// <summary>Query Store / plan cache cadence.</summary>
    public int QueryStatsMinutes { get; set; } = 60;

    /// <summary>Queries kept per ranking (CPU, duration, reads, executions) per interval.</summary>
    public int TopQueries { get; set; } = 50;

    public int JobsMinutes { get; set; } = 5;

    public int BackupsMinutes { get; set; } = 5;

    /// <summary>
    /// Databases searched for Ola Hallengren's <c>dbo.CommandLog</c> (read on the backups cadence). Empty means
    /// <see cref="DefaultCommandLogDatabases"/>; add your own DBA database if the table lives there.
    /// </summary>
    public IList<string> CommandLogDatabases { get; } = [];

    /// <summary>Where the Maintenance Solution installs <c>CommandLog</c> by default.</summary>
    public static IReadOnlyList<string> DefaultCommandLogDatabases { get; } = ["master", "msdb"];

    public int ErrorLogMinutes { get; set; } = 1;

    public int ConfigHours { get; set; } = 24;

    /// <summary>Local hour at which the daily index collection and weekly fragmentation scan may start.</summary>
    public int OffPeakStartHour { get; set; } = 1;

    /// <summary>Local hour after which no new off-peak work starts.</summary>
    public int OffPeakEndHour { get; set; } = 5;

    /// <summary>Day of the weekly fragmentation scan.</summary>
    public DayOfWeek FragmentationDay { get; set; } = DayOfWeek.Sunday;

    /// <summary>Only indexes with at least this many pages are checked for fragmentation (LIMITED mode).</summary>
    public int FragmentationMinPages { get; set; } = 1000;

    /// <summary>Heaps up to this many pages are scanned for forwarded records (DETAILED); larger heaps use SAMPLED.</summary>
    public int HeapDetailedMaxPages { get; set; } = 131_072;

    /// <summary>Include master, model, msdb and tempdb in index collection.</summary>
    public bool IncludeSystemDatabases { get; set; }

    public int CommandTimeoutSeconds { get; set; } = 30;

    /// <summary>Timeout for index and fragmentation queries (off-peak, potentially long).</summary>
    public int MaintenanceCommandTimeoutSeconds { get; set; } = 1800;
}

/// <summary>One SQL Server instance to monitor.</summary>
internal sealed class SqlInstanceOptions
{
    /// <summary>Name used in all data (e.g. "MSSQLSERVER", "SQLEXPRESS", "sql01").</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Data source: <c>tcp:host,port</c>, <c>host\instance</c> (needs SQL Browser) or <c>np:\host\pipe\...</c>.
    /// Shared memory and <c>(localdb)</c> names are not supported (managed networking, D-052).
    /// </summary>
    public string Server { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;

    /// <summary>"Windows" (the service account, <c>NT SERVICE\SysLenseAgent</c>) or "Sql".</summary>
    public string Authentication { get; set; } = "Windows";

    /// <summary>SQL login name when <see cref="Authentication"/> is "Sql".</summary>
    public string? UserName { get; set; }

    /// <summary>The SQL login password, DPAPI-protected (LocalMachine), base64. Written by <c>syslense-agent sql-add</c>.</summary>
    public string? PasswordProtected { get; set; }

    /// <summary>Optional, Mandatory or Strict. Remote instances should use Mandatory with a trusted certificate.</summary>
    public string Encrypt { get; set; } = "Optional";

    public bool TrustServerCertificate { get; set; }

    /// <summary>If not empty, only these databases are read (indexes, Query Store, fragmentation).</summary>
    public IList<string> IncludeDatabases { get; } = [];

    public IList<string> ExcludeDatabases { get; } = [];
}
