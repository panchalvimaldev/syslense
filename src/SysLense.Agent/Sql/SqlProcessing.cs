using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SysLense.Contracts;
using SysLense.Contracts.Payloads;

namespace SysLense.Agent.Sql;

/// <summary>A row of sys.dm_os_wait_stats.</summary>
internal readonly record struct WaitRow(string WaitType, long Tasks, long WaitMs, long SignalMs);

/// <summary>
/// Turns cumulative wait statistics into deltas per interval. A counter that went down (restart, or
/// <c>DBCC SQLPERF(...CLEAR)</c>) counts from zero. Benign waits (idle, background, sleep) are excluded.
/// </summary>
internal sealed class WaitStatsTracker
{
    /// <summary>Idle and background waits that say nothing about workload (after Paul Randal's widely used list).</summary>
    public static readonly IReadOnlySet<string> Benign = new HashSet<string>(StringComparer.Ordinal)
    {
        "BROKER_EVENTHANDLER", "BROKER_RECEIVE_WAITFOR", "BROKER_TASK_STOP", "BROKER_TO_FLUSH", "BROKER_TRANSMITTER",
        "CHECKPOINT_QUEUE", "CHKPT", "CLR_AUTO_EVENT", "CLR_MANUAL_EVENT", "CLR_SEMAPHORE", "CXCONSUMER",
        "DBMIRROR_DBM_EVENT", "DBMIRROR_EVENTS_QUEUE", "DBMIRROR_WORKER_QUEUE", "DBMIRRORING_CMD", "DIRTY_PAGE_POLL",
        "DISPATCHER_QUEUE_SEMAPHORE", "EXECSYNC", "FSAGENT", "FT_IFTS_SCHEDULER_IDLE_WAIT", "FT_IFTSHC_MUTEX",
        "HADR_CLUSAPI_CALL", "HADR_FILESTREAM_IOMGR_IOCOMPLETION", "HADR_LOGCAPTURE_WAIT", "HADR_NOTIFICATION_DEQUEUE",
        "HADR_TIMER_TASK", "HADR_WORK_QUEUE", "KSOURCE_WAKEUP", "LAZYWRITER_SLEEP", "LOGMGR_QUEUE", "MEMORY_ALLOCATION_EXT",
        "ONDEMAND_TASK_QUEUE", "PARALLEL_REDO_DRAIN_WORKER", "PARALLEL_REDO_LOG_CACHE", "PARALLEL_REDO_TRAN_LIST",
        "PARALLEL_REDO_WORKER_SYNC", "PARALLEL_REDO_WORKER_WAIT_WORK", "PREEMPTIVE_OS_FLUSHFILEBUFFERS",
        "PREEMPTIVE_XE_GETTARGETSTATE", "PVS_PREALLOCATE", "PWAIT_ALL_COMPONENTS_INITIALIZED", "PWAIT_DIRECTLOGCONSUMER_GETNEXT",
        "PWAIT_EXTENSIBILITY_CLEANUP_TASK", "QDS_PERSIST_TASK_MAIN_LOOP_SLEEP", "QDS_ASYNC_QUEUE",
        "QDS_CLEANUP_STALE_QUERIES_TASK_MAIN_LOOP_SLEEP", "QDS_SHUTDOWN_QUEUE", "REDO_THREAD_PENDING_WORK", "REQUEST_FOR_DEADLOCK_SEARCH",
        "RESOURCE_QUEUE", "SERVER_IDLE_CHECK", "SLEEP_BPOOL_FLUSH", "SLEEP_DBSTARTUP", "SLEEP_DCOMSTARTUP",
        "SLEEP_MASTERDBREADY", "SLEEP_MASTERMDREADY", "SLEEP_MASTERUPGRADED", "SLEEP_MSDBSTARTUP", "SLEEP_SYSTEMTASK",
        "SLEEP_TASK", "SLEEP_TEMPDBSTARTUP", "SNI_HTTP_ACCEPT", "SOS_WORK_DISPATCHER", "SP_SERVER_DIAGNOSTICS_SLEEP",
        "SQLTRACE_BUFFER_FLUSH", "SQLTRACE_INCREMENTAL_FLUSH_SLEEP", "SQLTRACE_WAIT_ENTRIES", "VDI_CLIENT_OTHER", "WAIT_FOR_RESULTS",
        "WAITFOR", "WAITFOR_TASKSHUTDOWN", "WAIT_XTP_RECOVERY", "WAIT_XTP_HOST_WAIT", "WAIT_XTP_OFFLINE_CKPT_NEW_LOG",
        "WAIT_XTP_CKPT_CLOSE", "XE_DISPATCHER_JOIN", "XE_DISPATCHER_WAIT", "XE_TIMER_EVENT", "XE_LIVE_TARGET_TVF",
    };

    private Dictionary<string, WaitRow>? _previous;
    private DateTime _previousUtc;

    /// <summary>
    /// Records a snapshot. Returns the deltas since the previous snapshot once at least <paramref name="minInterval"/>
    /// has passed (the snapshot then becomes the new baseline), else null.
    /// </summary>
    public SqlWaitsPayload? Update(string instance, IReadOnlyList<WaitRow> rows, DateTime nowUtc, TimeSpan minInterval)
    {
        if (_previous is null)
        {
            Baseline(rows, nowUtc);
            return null;
        }

        if (nowUtc - _previousUtc < minInterval)
        {
            return null;
        }

        var deltas = new List<SqlWaitDelta>();
        foreach (var r in rows)
        {
            if (Benign.Contains(r.WaitType) || r.WaitType.StartsWith("SLEEP_", StringComparison.Ordinal))
            {
                continue;
            }

            _previous.TryGetValue(r.WaitType, out var p);
            var reset = r.WaitMs < p.WaitMs || r.Tasks < p.Tasks;
            var d = reset
                ? new SqlWaitDelta(r.WaitType, r.WaitMs, r.SignalMs, r.Tasks)
                : new SqlWaitDelta(r.WaitType, r.WaitMs - p.WaitMs, r.SignalMs - p.SignalMs, r.Tasks - p.Tasks);
            if (d.WaitMs > 0 || d.Tasks > 0)
            {
                deltas.Add(d);
            }
        }

        var payload = new SqlWaitsPayload(instance, _previousUtc, nowUtc, deltas.OrderByDescending(d => d.WaitMs).ToList());
        Baseline(rows, nowUtc);
        return payload;
    }

    public void Reset() => _previous = null;

    private void Baseline(IReadOnlyList<WaitRow> rows, DateTime nowUtc)
    {
        _previous = rows.ToDictionary(r => r.WaitType, StringComparer.Ordinal);
        _previousUtc = nowUtc;
    }
}

/// <summary>A row of sys.dm_os_performance_counters (object name without the instance prefix).</summary>
internal readonly record struct CounterRow(string Object, string Counter, string Instance, long Value, int Type);

/// <summary>Maps SQL Server performance counters to metrics; per-second counters are turned into rates.</summary>
internal sealed class SqlCounterSampler
{
    /// <summary>cntr_type of cumulative "/sec" counters.</summary>
    public const int PerSecondType = 272696576;

    private static readonly (string Object, string Counter, string Instance, string Metric, double Scale)[] s_map =
    [
        ("Buffer Manager", "Page life expectancy", "", MetricNames.SqlPageLifeExpectancyS, 1),
        ("Buffer Manager", "Lazy writes/sec", "", MetricNames.SqlLazyWritesPerSec, 1),
        ("Buffer Manager", "Page reads/sec", "", MetricNames.SqlPageReadsPerSec, 1),
        ("Buffer Manager", "Page writes/sec", "", MetricNames.SqlPageWritesPerSec, 1),
        ("Memory Manager", "Total Server Memory (KB)", "", MetricNames.SqlTotalServerMemoryBytes, 1024),
        ("Memory Manager", "Target Server Memory (KB)", "", MetricNames.SqlTargetServerMemoryBytes, 1024),
        ("Memory Manager", "Memory Grants Pending", "", MetricNames.SqlMemoryGrantsPending, 1),
        ("General Statistics", "User Connections", "", MetricNames.SqlUserConnections, 1),
        ("General Statistics", "Processes blocked", "", MetricNames.SqlProcessesBlocked, 1),
        ("SQL Statistics", "Batch Requests/sec", "", MetricNames.SqlBatchRequestsPerSec, 1),
        ("SQL Statistics", "SQL Compilations/sec", "", MetricNames.SqlCompilationsPerSec, 1),
        ("SQL Statistics", "SQL Re-Compilations/sec", "", MetricNames.SqlRecompilationsPerSec, 1),
        ("Locks", "Number of Deadlocks/sec", "_Total", MetricNames.SqlDeadlocksPerSec, 1),
    ];

    private readonly Dictionary<string, (long Value, DateTime Time)> _previous = new(StringComparer.Ordinal);

    /// <summary>Counter names to query (counter_name IN (...)).</summary>
    public static IEnumerable<string> CounterNames => s_map.Select(m => m.Counter).Distinct(StringComparer.Ordinal);

    /// <summary>Metric samples for one snapshot. Rates need two snapshots, so the first returns only point-in-time values.</summary>
    public IReadOnlyList<(string Metric, double Value)> Sample(IReadOnlyList<CounterRow> rows, DateTime nowUtc)
    {
        var result = new List<(string, double)>();
        foreach (var m in s_map)
        {
            var row = rows.FirstOrDefault(r => string.Equals(r.Object, m.Object, StringComparison.OrdinalIgnoreCase)
                && string.Equals(r.Counter, m.Counter, StringComparison.OrdinalIgnoreCase)
                && string.Equals(r.Instance, m.Instance, StringComparison.OrdinalIgnoreCase));
            if (row.Counter is null)
            {
                continue;
            }

            if (row.Type != PerSecondType)
            {
                result.Add((m.Metric, row.Value * m.Scale));
                continue;
            }

            if (_previous.TryGetValue(m.Metric, out var p) && row.Value >= p.Value && nowUtc > p.Time)
            {
                result.Add((m.Metric, (row.Value - p.Value) / (nowUtc - p.Time).TotalSeconds * m.Scale));
            }

            _previous[m.Metric] = (row.Value, nowUtc);
        }

        return result;
    }

    /// <summary>"SQLServer:Buffer Manager" / "MSSQL$SQLEXPRESS:Buffer Manager" → "Buffer Manager".</summary>
    public static string ObjectWithoutPrefix(string objectName)
    {
        var i = objectName.IndexOf(':', StringComparison.Ordinal);
        return (i >= 0 ? objectName[(i + 1)..] : objectName).Trim();
    }
}

/// <summary>Cumulative totals of one plan cache entry (one statement of one cached plan).</summary>
/// <param name="Key">Identity of the entry (plan handle + statement offsets).</param>
/// <param name="CreationTime">When the plan was cached (server local time).</param>
/// <param name="WorkerTimeUs">CPU microseconds.</param>
internal sealed record PlanCacheRow(
    string Key,
    string PlanHandle,
    int StatementStart,
    int StatementEnd,
    string QueryHash,
    string? PlanHash,
    DateTime CreationTime,
    long Executions,
    long WorkerTimeUs,
    long ElapsedTimeUs,
    long MaxElapsedTimeUs,
    long LogicalReads,
    long PhysicalReads,
    long LogicalWrites);

/// <summary>Activity of one query hash over an interval, with the busiest cache entry (for fetching its text).</summary>
internal sealed record PlanCacheDelta(
    string QueryHash,
    string? PlanHash,
    PlanCacheRow Representative,
    long Executions,
    double CpuMs,
    double DurationMs,
    double MaxDurationMs,
    long LogicalReads,
    long PhysicalReads,
    long LogicalWrites);

/// <summary>
/// Computes plan cache activity between two snapshots of sys.dm_exec_query_stats. Entries present in both count
/// their growth; entries cached after the previous snapshot count fully; entries that disappeared (evicted) are
/// lost for the interval. Totals are grouped by query hash. Only compact numbers are kept between snapshots.
/// </summary>
internal sealed class PlanCacheTracker
{
    private Dictionary<string, Totals>? _previous;
    private DateTime _previousServerTime;

    public DateTime? PreviousUtc { get; private set; }

    /// <summary>Records a snapshot; returns the interval's activity by query hash, or null for the first snapshot.</summary>
    /// <param name="serverNow">Server local time of the snapshot (creation_time is server local time).</param>
    public IReadOnlyList<PlanCacheDelta>? Update(IReadOnlyList<PlanCacheRow> rows, DateTime serverNow, DateTime nowUtc)
    {
        var previous = _previous;
        var previousTime = _previousServerTime;
        _previous = rows.ToDictionary(r => r.Key, r => new Totals(r.CreationTime, r.Executions, r.WorkerTimeUs, r.ElapsedTimeUs,
            r.MaxElapsedTimeUs, r.LogicalReads, r.PhysicalReads, r.LogicalWrites), StringComparer.Ordinal);
        _previousServerTime = serverNow;
        var hadBaseline = previous is not null;
        PreviousUtc = hadBaseline ? PreviousUtc : null;
        if (!hadBaseline)
        {
            PreviousUtc = nowUtc;
            return null;
        }

        var groups = new Dictionary<string, Accumulator>(StringComparer.Ordinal);
        foreach (var r in rows)
        {
            Totals d;
            if (previous!.TryGetValue(r.Key, out var p) && p.Created == r.CreationTime)
            {
                d = new Totals(r.CreationTime, r.Executions - p.Executions, r.WorkerTimeUs - p.WorkerUs, r.ElapsedTimeUs - p.ElapsedUs,
                    r.MaxElapsedTimeUs > p.MaxElapsedUs ? r.MaxElapsedTimeUs : 0, r.LogicalReads - p.LogicalReads,
                    r.PhysicalReads - p.PhysicalReads, r.LogicalWrites - p.LogicalWrites);
            }
            else if (r.CreationTime >= previousTime)
            {
                d = new Totals(r.CreationTime, r.Executions, r.WorkerTimeUs, r.ElapsedTimeUs, r.MaxElapsedTimeUs, r.LogicalReads,
                    r.PhysicalReads, r.LogicalWrites);
            }
            else
            {
                continue; // Cached before the previous snapshot but not seen then (snapshot limit): unknown growth.
            }

            if (d.Executions <= 0 || d.WorkerUs < 0 || d.ElapsedUs < 0)
            {
                continue;
            }

            if (!groups.TryGetValue(r.QueryHash, out var acc))
            {
                acc = new Accumulator(r);
                groups[r.QueryHash] = acc;
            }

            acc.Add(r, d);
        }

        PreviousUtc = nowUtc;
        return groups.Values.Select(a => a.ToDelta()).ToList();
    }

    /// <summary>The union of the top <paramref name="top"/> by CPU, duration, logical reads and executions.</summary>
    public static IReadOnlyList<PlanCacheDelta> Top(IReadOnlyList<PlanCacheDelta> deltas, int top)
    {
        var keep = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ranking in new Func<PlanCacheDelta, double>[] { d => d.CpuMs, d => d.DurationMs, d => d.LogicalReads, d => d.Executions })
        {
            foreach (var d in deltas.OrderByDescending(ranking).Take(top))
            {
                keep.Add(d.QueryHash);
            }
        }

        return deltas.Where(d => keep.Contains(d.QueryHash)).OrderByDescending(d => d.CpuMs).ToList();
    }

    private readonly record struct Totals(DateTime Created, long Executions, long WorkerUs, long ElapsedUs, long MaxElapsedUs,
        long LogicalReads, long PhysicalReads, long LogicalWrites);

    private sealed class Accumulator(PlanCacheRow first)
    {
        private PlanCacheRow _representative = first;
        private long _representativeCpu = -1;
        private long _executions;
        private long _worker;
        private long _elapsed;
        private long _maxElapsed;
        private long _logicalReads;
        private long _physicalReads;
        private long _writes;

        public void Add(PlanCacheRow row, Totals d)
        {
            _executions += d.Executions;
            _worker += d.WorkerUs;
            _elapsed += d.ElapsedUs;
            _maxElapsed = Math.Max(_maxElapsed, d.MaxElapsedUs);
            _logicalReads += d.LogicalReads;
            _physicalReads += d.PhysicalReads;
            _writes += d.LogicalWrites;
            if (d.WorkerUs > _representativeCpu)
            {
                _representative = row;
                _representativeCpu = d.WorkerUs;
            }
        }

        public PlanCacheDelta ToDelta()
        {
            // When no entry set a new lifetime maximum in the interval, the average is the best known bound.
            var maxMs = _maxElapsed > 0 ? _maxElapsed / 1000.0 : _elapsed / 1000.0 / _executions;
            return new PlanCacheDelta(_representative.QueryHash, _representative.PlanHash, _representative, _executions, _worker / 1000.0,
                _elapsed / 1000.0, maxMs, _logicalReads, _physicalReads, _writes);
        }
    }
}

/// <summary>Formatting of SQL Agent dates, durations and schedules, and masking of secrets in job steps.</summary>
internal static partial class SqlAgentFormat
{
    /// <summary>msdb run_date (yyyymmdd) and run_time (hhmmss) as a local DateTime, or null if invalid/zero.</summary>
    public static DateTime? AgentDateTime(int date, int time)
    {
        if (date <= 19000101)
        {
            return null;
        }

        try
        {
            return new DateTime(date / 10000, date / 100 % 100, date % 100, time / 10000, time / 100 % 100, time % 100, DateTimeKind.Unspecified);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>msdb run_duration (HHMMSS, hours may exceed 99) in seconds.</summary>
    public static long DurationSeconds(int runDuration) =>
        runDuration < 0 ? 0 : runDuration / 10000 * 3600L + runDuration / 100 % 100 * 60 + runDuration % 100;

    /// <summary>sysjobhistory run_status as text.</summary>
    public static string RunStatus(int status) => status switch
    {
        0 => "Failed",
        1 => "Succeeded",
        2 => "Retry",
        3 => "Canceled",
        4 => "InProgress",
        _ => "Unknown",
    };

    /// <summary>sysjobsteps on_success/on_fail action as text.</summary>
    public static string StepAction(int action, int stepId) => action switch
    {
        1 => "Quit with success",
        2 => "Quit with failure",
        3 => "Go to next step",
        4 => string.Create(CultureInfo.InvariantCulture, $"Go to step {stepId}"),
        _ => "Unknown",
    };

    /// <summary>A sysschedules row as text, e.g. "Daily at 04:00", "Weekly on Sun, Wed every 15 minutes between 08:00 and 18:00".</summary>
    public static string ScheduleDescription(int freqType, int freqInterval, int subdayType, int subdayInterval, int relativeInterval,
        int recurrenceFactor, int activeStartDate, int activeStartTime, int activeEndTime)
    {
        string Time(int t) => string.Create(CultureInfo.InvariantCulture, $"{t / 10000:00}:{t / 100 % 100:00}");
        var when = subdayType switch
        {
            2 or 4 or 8 => string.Create(CultureInfo.InvariantCulture,
                $"every {subdayInterval} {(subdayType == 2 ? "seconds" : subdayType == 4 ? "minutes" : "hours")} between {Time(activeStartTime)} and {Time(activeEndTime)}"),
            _ => "at " + Time(activeStartTime),
        };

        string[] days = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"];
        string Every(int n, string unit) => n <= 1 ? string.Empty : string.Create(CultureInfo.InvariantCulture, $" every {n} {unit}");
        return freqType switch
        {
            1 => $"Once on {AgentDateTime(activeStartDate, activeStartTime)?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "?"} {when}",
            4 => $"Daily{Every(freqInterval, "days")} {when}",
            8 => $"Weekly on {string.Join(", ", days.Where((_, i) => (freqInterval & (1 << i)) != 0))}{Every(recurrenceFactor, "weeks")} {when}",
            16 => string.Create(CultureInfo.InvariantCulture, $"Monthly on day {freqInterval}{Every(recurrenceFactor, "months")} {when}"),
            32 => $"Monthly on the {Relative(relativeInterval)} {RelativeDay(freqInterval)}{Every(recurrenceFactor, "months")} {when}",
            64 => "When SQL Server Agent starts",
            128 => "When the CPU is idle",
            _ => "Unknown schedule",
        };
    }

    /// <summary>Masks passwords and secrets in job step commands, then truncates.</summary>
    public static string? MaskSecrets(string? command, int maxLength = 4000)
    {
        if (string.IsNullOrEmpty(command))
        {
            return command;
        }

        // T-SQL clauses first (PASSWORD = N'…'), then connection-string style, then command-line switches.
        var masked = SecretClause().Replace(command, "$1 '***'");
        masked = PasswordAssignment().Replace(masked, m => m.Groups[2].Value == "'***'" ? m.Value : m.Groups[1].Value + "=***");
        masked = CommandLinePassword().Replace(masked, "$1 ***");
        return masked.Length > maxLength ? masked[..maxLength] : masked;
    }

    /// <summary>Text truncated to <paramref name="max"/> characters.</summary>
    public static string? Truncate(string? text, int max) => text is null || text.Length <= max ? text : text[..max];

    /// <summary>16-character hex form of a binary hash (query_hash, plan_handle…).</summary>
    public static string Hex(byte[] bytes) => "0x" + Convert.ToHexString(bytes);

    private static string Relative(int r) => r switch { 1 => "first", 2 => "second", 4 => "third", 8 => "fourth", 16 => "last", _ => "?" };

    private static string RelativeDay(int d) => d switch
    {
        1 => "Sunday", 2 => "Monday", 3 => "Tuesday", 4 => "Wednesday", 5 => "Thursday", 6 => "Friday", 7 => "Saturday",
        8 => "day", 9 => "weekday", 10 => "weekend day", _ => "?",
    };

    [GeneratedRegex(@"(?i)\b(password|pwd|passwd)\s*[=:]\s*(""[^""]*""|'[^']*'|[^;\s'""]+)")]
    private static partial Regex PasswordAssignment();

    [GeneratedRegex(@"(?<=\s|^)(-P|/P|--password)\s+(""[^""]*""|'[^']*'|\S+)")]
    private static partial Regex CommandLinePassword();

    [GeneratedRegex(@"(?i)\b(SECRET\s*=|IDENTIFIED\s+BY|PASSWORD\s*=)\s*N?'[^']*'")]
    private static partial Regex SecretClause();

    /// <summary>Plain-text key/value pairs for diagnostics (never contains secrets).</summary>
    public static string Describe(IEnumerable<(string Key, string? Value)> pairs)
    {
        var sb = new StringBuilder();
        foreach (var (k, v) in pairs)
        {
            sb.Append(k).Append('=').Append(v).Append("; ");
        }

        return sb.ToString().TrimEnd(' ', ';');
    }
}
