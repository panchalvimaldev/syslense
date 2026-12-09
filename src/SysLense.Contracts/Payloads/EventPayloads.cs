#pragma warning disable CS1573 // Positional parameters are self-describing; only non-obvious ones carry <param> docs.

namespace SysLense.Contracts.Payloads;

// Windows Event Log (SPEC §5.4), custom application logs (SPEC §5.5) and scheduled tasks (SPEC §5.6).
// Times are UTC. Messages are redacted by the Agent before storage (SPEC §12).

/// <summary>New Windows events since the previous batch (errors, warnings and a short list of notable informational events).</summary>
public sealed record WindowsEventsPayload(IReadOnlyList<WindowsEvent> Events);

/// <summary>One Windows event.</summary>
/// <param name="Channel">Log name, e.g. System or Application.</param>
/// <param name="RecordId">Event record id within the channel (increases; restarts when the log is cleared).</param>
/// <param name="Provider">Event source, e.g. "Service Control Manager", "Microsoft-Windows-WAS".</param>
/// <param name="Level">One of <see cref="WindowsEventLevels"/>.</param>
/// <param name="Category">One of <see cref="WindowsEventCategories"/>, derived from provider and event id (not message text, so it works on every Windows language).</param>
/// <param name="Subject">What the event is about when known: application pool, service, faulting application or SQL instance.</param>
/// <param name="Message">Rendered message, redacted and truncated; null if the provider's message file is missing.</param>
public sealed record WindowsEvent(
    DateTime TimestampUtc,
    string Channel,
    long RecordId,
    string Provider,
    int EventId,
    string Level,
    string Category,
    string? Subject,
    string? Message);

/// <summary>Windows event levels.</summary>
public static class WindowsEventLevels
{
    /// <summary>Level 1.</summary>
    public const string Critical = "Critical";

    /// <summary>Level 2.</summary>
    public const string Error = "Error";

    /// <summary>Level 3.</summary>
    public const string Warning = "Warning";

    /// <summary>Level 0 or 4 (only notable events of this level are collected).</summary>
    public const string Information = "Information";
}

/// <summary>Categories of Windows events.</summary>
public static class WindowsEventCategories
{
    /// <summary>The previous shutdown was unexpected (EventLog 6008, Kernel-Power 41).</summary>
    public const string UnexpectedShutdown = "unexpected_shutdown";

    /// <summary>Planned shutdown or restart (User32 1074, EventLog 6006, Kernel-General 13).</summary>
    public const string Shutdown = "shutdown";

    /// <summary>The system started (EventLog 6005, Kernel-General 12).</summary>
    public const string Startup = "startup";

    /// <summary>Disk, controller, NTFS or volume errors.</summary>
    public const string Disk = "disk";

    /// <summary>Low virtual memory and other resource exhaustion.</summary>
    public const string Resource = "resource";

    /// <summary>.NET runtime and ASP.NET errors.</summary>
    public const string DotNet = "dotnet";

    /// <summary>Application crashes and hangs, Windows Error Reporting.</summary>
    public const string AppCrash = "app_crash";

    /// <summary>IIS / WAS: application pool recycles, rapid-fail protection, worker process failures.</summary>
    public const string Iis = "iis";

    /// <summary>Service Control Manager: service crashes, start failures, timeouts.</summary>
    public const string Service = "service";

    /// <summary>SQL Server and SQL Server Agent events.</summary>
    public const string Sql = "sql";

    /// <summary>Software changes: Windows Update and installer events.</summary>
    public const string Change = "change";

    /// <summary>Anything else.</summary>
    public const string Other = "other";
}

/// <summary>Notable custom application log entries (warnings and above, plus entries that match an event rule).</summary>
public sealed record AppLogEntriesPayload(IReadOnlyList<AppLogEntry> Entries);

/// <summary>One custom application log entry (one or more physical lines).</summary>
/// <param name="Source">Configured source name.</param>
/// <param name="Level">One of <see cref="AppLogLevels"/>.</param>
/// <param name="Message">Message with continuation lines (stack traces), redacted and truncated.</param>
/// <param name="Event">Name of the event rule that matched (e.g. "backup_completed"), or null.</param>
/// <param name="Entity">What the entry is about (e.g. a database or job name), from the line pattern or an event rule.</param>
/// <param name="DurationMs">Duration reported by the entry.</param>
/// <param name="SizeBytes">Size reported by the entry.</param>
/// <param name="BytesPerSecond">Throughput reported by the entry (e.g. upload speed).</param>
/// <param name="Attributes">Other named values captured by the patterns (redacted).</param>
/// <param name="File">File name the entry was read from.</param>
/// <param name="Lines">Physical lines in the entry.</param>
public sealed record AppLogEntry(
    string Source,
    DateTime TimestampUtc,
    string Level,
    string Message,
    string? Event,
    string? Entity,
    double? DurationMs,
    long? SizeBytes,
    double? BytesPerSecond,
    IReadOnlyDictionary<string, string>? Attributes,
    string File,
    int Lines);

/// <summary>Per-minute entry counts of custom application logs.</summary>
public sealed record AppLogMinutesPayload(IReadOnlyList<AppLogMinute> Rows);

/// <summary>Entry counts of one source in one minute.</summary>
/// <param name="Warnings">Entries at Warning level.</param>
/// <param name="Errors">Entries at Error or Critical level.</param>
/// <param name="Dropped">Notable entries not sent because the per-minute cap was reached.</param>
public sealed record AppLogMinute(string Source, DateTime MinuteUtc, int Total, int Warnings, int Errors, int Dropped);

/// <summary>Configured custom log sources and how reading them is going.</summary>
public sealed record AppLogSourcesPayload(DateTime TimestampUtc, IReadOnlyList<AppLogSourceStatus> Sources);

/// <summary>Status of one custom log source.</summary>
/// <param name="Format">"regex" or "jsonl".</param>
/// <param name="Preset">Built-in preset the source is based on, or null.</param>
/// <param name="FilesMatched">Files in the folder that match the pattern.</param>
/// <param name="FilesTracked">Files being followed (recently written ones).</param>
/// <param name="BytesBehind">Bytes written but not yet read.</param>
/// <param name="LinesRejected">Lines that started no entry and could not continue one (format mismatch).</param>
/// <param name="Problem">Why the source cannot be read, or null.</param>
public sealed record AppLogSourceStatus(
    string Name,
    string Folder,
    string FilePattern,
    string Format,
    string? Preset,
    int FilesMatched,
    int FilesTracked,
    DateTime? LastWriteUtc,
    long BytesBehind,
    long LinesParsed,
    long LinesRejected,
    string? Problem);

/// <summary>Normalised log levels of custom application logs.</summary>
public static class AppLogLevels
{
    /// <summary>TRACE, VERBOSE, VRB.</summary>
    public const string Trace = "Trace";

    /// <summary>DEBUG, DBG.</summary>
    public const string Debug = "Debug";

    /// <summary>INFO, INFORMATION, INF, NOTICE (and entries without a level).</summary>
    public const string Information = "Information";

    /// <summary>WARN, WARNING, WRN.</summary>
    public const string Warning = "Warning";

    /// <summary>ERROR, ERR, FAIL.</summary>
    public const string Error = "Error";

    /// <summary>FATAL, CRITICAL, CRIT, FTL, ALERT, EMERG.</summary>
    public const string Critical = "Critical";

    /// <summary>Levels in increasing severity.</summary>
    public static IReadOnlyList<string> Ordered { get; } = [Trace, Debug, Information, Warning, Error, Critical];

    /// <summary>Position of <paramref name="level"/> in <see cref="Ordered"/> (Information if unknown).</summary>
    public static int Rank(string? level)
    {
        for (var i = 0; i < Ordered.Count; i++)
        {
            if (string.Equals(Ordered[i], level, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return 2;
    }
}

/// <summary>Windows Task Scheduler tasks outside <c>\Microsoft\</c> (sent when anything changes, and hourly).</summary>
/// <param name="Problem">Why tasks could not be read, or null.</param>
public sealed record ScheduledTasksPayload(DateTime TimestampUtc, IReadOnlyList<ScheduledTaskInfo> Tasks, string? Problem);

/// <summary>One scheduled task.</summary>
/// <param name="Path">Full task path, e.g. <c>\Backups\Nightly upload</c>.</param>
/// <param name="State">Unknown, Disabled, Queued, Ready or Running.</param>
/// <param name="RunAs">Account the task runs as.</param>
/// <param name="Actions">Readable actions, e.g. <c>C:\Tools\upload.exe --target ***</c> (secrets masked).</param>
/// <param name="Triggers">Readable triggers, e.g. "Daily at 04:00", "At startup".</param>
/// <param name="LastResult">Last run result (HRESULT / exit code); null if the task never ran.</param>
/// <param name="LastResultText">Readable last result, e.g. "Success", "Exit code 1".</param>
/// <param name="ExecutionTimeLimit">ISO 8601 duration after which the task is stopped (e.g. PT72H), or null for none.</param>
public sealed record ScheduledTaskInfo(
    string Path,
    bool Enabled,
    string State,
    string? Author,
    string? RunAs,
    IReadOnlyList<string> Actions,
    IReadOnlyList<string> Triggers,
    DateTime? LastRunUtc,
    int? LastResult,
    string? LastResultText,
    DateTime? NextRunUtc,
    int MissedRuns,
    string? ExecutionTimeLimit);

/// <summary>Scheduled task runs observed since the previous batch.</summary>
public sealed record ScheduledTaskRunsPayload(IReadOnlyList<ScheduledTaskRun> Runs);

/// <summary>One run of a scheduled task.</summary>
/// <param name="StartUtc">Start time reported by Task Scheduler.</param>
/// <param name="EndUtc">
/// When the agent first saw the task no longer running (accurate to the collection interval); null if the run
/// started and finished between two checks.
/// </param>
/// <param name="Result">Result (exit code / HRESULT) once finished.</param>
public sealed record ScheduledTaskRun(string Path, DateTime StartUtc, DateTime? EndUtc, int? Result, string? ResultText);
