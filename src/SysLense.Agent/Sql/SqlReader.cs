using System.Data;
using System.Data.Common;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using SysLense.Agent.Configuration;
using SysLense.Contracts.Payloads;

namespace SysLense.Agent.Sql;

/// <summary>What a connection test found: identity, permissions and the databases that can be read.</summary>
/// <param name="TzOffsetMinutes">Server UTC offset now (DMV times are server local time).</param>
/// <param name="ErrorLogPath">Path of the current ERRORLOG file, as SQL Server reports it.</param>
internal sealed record SqlProbe(
    string Version,
    int MajorVersion,
    string LoginName,
    int TzOffsetMinutes,
    DateTime StartTimeUtc,
    string? ErrorLogPath,
    bool ViewServerState,
    bool MsdbJobs,
    bool MsdbBackups,
    IReadOnlyList<string> MissingPermissions,
    IReadOnlyList<string> DatabasesWithoutAccess,
    IReadOnlyList<SqlDatabaseRef> Databases);

/// <summary>An online database the login can read.</summary>
internal sealed record SqlDatabaseRef(int Id, string Name, bool IsSystem, bool QueryStoreOn);

/// <summary>A running request (or an idle session blocking others), with its raw statement text.</summary>
internal sealed record RawRequest(
    int SessionId,
    string? Database,
    string Status,
    string? Command,
    string? WaitType,
    long WaitMs,
    int? BlockingSessionId,
    long CpuMs,
    long ElapsedMs,
    long LogicalReads,
    long Writes,
    int? Dop,
    long? GrantedMemoryKb,
    string? QueryHash,
    string? Text,
    string? ObjectName,
    string? HostName,
    string? ProgramName,
    string? LoginName,
    int? OpenTransactions);

/// <summary>A snapshot of the plan cache and the server's local time when it was taken.</summary>
internal sealed record PlanCacheSnapshot(DateTime ServerNow, IReadOnlyList<PlanCacheRow> Rows);

/// <summary>The statement text of a plan cache entry.</summary>
internal sealed record StatementText(string Key, string? Database, string? ObjectName, string? Text);

/// <summary>Query Store totals of one query hash over an interval (raw text).</summary>
internal sealed record QueryStoreRow(
    string QueryHash,
    string? PlanHash,
    long QueryId,
    string? Text,
    string? ObjectName,
    long Executions,
    double CpuMs,
    double DurationMs,
    double MaxDurationMs,
    long LogicalReads,
    long PhysicalReads,
    long LogicalWrites);

/// <summary>Converts server local times to UTC: through Windows time zone rules for local instances, else by the current offset.</summary>
internal sealed class ServerClock(bool isLocal, int tzOffsetMinutes)
{
    public static readonly ServerClock Utc = new(false, 0);

    public DateTime ToUtc(DateTime serverLocal)
    {
        if (isLocal)
        {
            try
            {
                return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(serverLocal, DateTimeKind.Unspecified), TimeZoneInfo.Local);
            }
            catch (ArgumentException)
            {
                // Invalid local time (inside a DST gap): fall back to the offset.
            }
        }

        return DateTime.SpecifyKind(serverLocal.AddMinutes(-tzOffsetMinutes), DateTimeKind.Utc);
    }

    public DateTime? ToUtc(DateTime? serverLocal) => serverLocal is { } v ? ToUtc(v) : null;
}

/// <summary>Reads SQL Server; every query is read-only (SPEC §1.1). Implemented by <see cref="SqlReader"/>.</summary>
internal interface ISqlReader
{
    Task<SqlProbe> ProbeAsync(SqlInstanceTarget target, CancellationToken cancellationToken);

    Task<IReadOnlyList<WaitRow>> ReadWaitsAsync(SqlInstanceTarget target, CancellationToken cancellationToken);

    Task<IReadOnlyList<CounterRow>> ReadCountersAsync(SqlInstanceTarget target, CancellationToken cancellationToken);

    Task<IReadOnlyList<RawRequest>> ReadRequestsAsync(SqlInstanceTarget target, int longRunningMs, CancellationToken cancellationToken);

    Task<SqlMemoryPayload> ReadMemoryAsync(SqlInstanceTarget target, DateTime nowUtc, CancellationToken cancellationToken);

    Task<PlanCacheSnapshot> ReadPlanCacheAsync(SqlInstanceTarget target, int maxRows, CancellationToken cancellationToken);

    Task<IReadOnlyList<StatementText>> ReadStatementTextsAsync(SqlInstanceTarget target, IReadOnlyList<PlanCacheRow> rows, CancellationToken cancellationToken);

    Task<IReadOnlyList<QueryStoreRow>> ReadQueryStoreAsync(SqlInstanceTarget target, string database, DateTimeOffset fromUtc, DateTimeOffset toUtc,
        int maxRows, CancellationToken cancellationToken);

    Task<SqlConfigPayload> ReadConfigAsync(SqlInstanceTarget target, SqlProbe probe, ServerClock clock, DateTime nowUtc, CancellationToken cancellationToken);

    Task<SqlJobsPayload> ReadJobsAsync(SqlInstanceTarget target, ServerClock clock, DateTime nowUtc, CancellationToken cancellationToken);

    Task<IReadOnlyList<SqlJobRun>> ReadJobHistoryAsync(SqlInstanceTarget target, ServerClock clock, long sinceId, DateTime minServerLocal, int maxRows,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<SqlBackup>> ReadBackupsAsync(SqlInstanceTarget target, ServerClock clock, int tzOffsetMinutes, long sinceId, DateTime minServerLocal,
        int maxRows, CancellationToken cancellationToken);

    Task<SqlIndexesPayload> ReadIndexesAsync(SqlInstanceTarget target, ServerClock clock, string database, DateTime startUtc, DateTime nowUtc,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<SqlFragmentation>> ReadFragmentationAsync(SqlInstanceTarget target, string database, int minPages, int heapDetailedMaxPages,
        CancellationToken cancellationToken);

    /// <summary>New rows of <c>dbo.CommandLog</c> in <paramref name="database"/>, or why it cannot be read.</summary>
    Task<CommandLogRead> ReadCommandLogAsync(SqlInstanceTarget target, ServerClock clock, string database, long sinceId, DateTime minServerLocal,
        int maxRows, CancellationToken cancellationToken);
}

/// <summary>Whether a database has a readable <c>dbo.CommandLog</c>.</summary>
internal enum CommandLogAccess
{
    /// <summary>No such table (Ola Hallengren's Maintenance Solution is not installed there): nothing to report.</summary>
    Missing,
    /// <summary>The table exists but the login cannot read it (or cannot open the database).</summary>
    NoPermission,
    /// <summary>Read.</summary>
    Readable,
}

internal sealed record CommandLogRead(CommandLogAccess Access, IReadOnlyList<SqlMaintenanceCommand> Commands);

/// <summary>
/// The SQL Server queries. Each batch runs with <c>LOCK_TIMEOUT 5000</c>, READ UNCOMMITTED and <c>DEADLOCK_PRIORITY LOW</c>
/// so it never waits long on, or wins a deadlock against, the workload. Compatible with SQL Server 2016 (no STRING_AGG).
/// </summary>
internal sealed class SqlReader(IOptions<AgentOptions> options) : ISqlReader
{
    private const string Prelude = "SET LOCK_TIMEOUT 5000; SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED; SET DEADLOCK_PRIORITY LOW; SET NOCOUNT ON;\n";

    /// <summary>sys.configurations entries kept in the configuration snapshot.</summary>
    internal static readonly string[] ConfigurationNames =
    [
        "max server memory (MB)", "min server memory (MB)", "max degree of parallelism", "cost threshold for parallelism",
        "optimize for ad hoc workloads", "backup compression default", "remote admin connections", "xp_cmdshell",
        "clr enabled", "max worker threads", "fill factor (%)", "priority boost", "lightweight pooling", "Database Mail XPs",
        "blocked process threshold (s)", "default trace enabled", "query wait (s)", "min memory per query (KB)",
    ];

    private SqlCollectorOptions O => options.Value.Collectors.Sql;

    public async Task<SqlProbe> ProbeAsync(SqlInstanceTarget target, CancellationToken cancellationToken)
    {
        const string Sql = Prelude + """
            SELECT CONVERT(nvarchar(128), SERVERPROPERTY('ProductVersion')), SUSER_NAME(), DATEPART(TZOFFSET, SYSDATETIMEOFFSET()),
                   CONVERT(nvarchar(4000), SERVERPROPERTY('ErrorLogFileName')),
                   HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW SERVER STATE'), HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW ANY DEFINITION'),
                   HAS_PERMS_BY_NAME('msdb.dbo.sysjobs', 'OBJECT', 'SELECT'), HAS_PERMS_BY_NAME('msdb.dbo.sysjobhistory', 'OBJECT', 'SELECT'),
                   HAS_PERMS_BY_NAME('msdb.dbo.sysjobsteps', 'OBJECT', 'SELECT'), HAS_PERMS_BY_NAME('msdb.dbo.sysschedules', 'OBJECT', 'SELECT'),
                   HAS_PERMS_BY_NAME('msdb.dbo.backupset', 'OBJECT', 'SELECT'), HAS_PERMS_BY_NAME('msdb.dbo.backupmediafamily', 'OBJECT', 'SELECT');
            SELECT sqlserver_start_time FROM sys.dm_os_sys_info WHERE HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW SERVER STATE') = 1;
            SELECT database_id, name, HAS_DBACCESS(name), is_query_store_on FROM sys.databases WHERE state = 0 AND database_id <> 2 ORDER BY name;
            """;
        await using var c = await OpenAsync(target, null, cancellationToken).ConfigureAwait(false);
        await using var cmd = Command(c, Sql, O.CommandTimeoutSeconds);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        await r.ReadAsync(cancellationToken).ConfigureAwait(false);
        var version = S(r, 0);
        var login = S(r, 1);
        var tz = I(r, 2);
        var errorLog = NS(r, 3);
        var missing = new List<string>();
        var viewServerState = Perm(r, 4, "VIEW SERVER STATE", missing);
        Perm(r, 5, "VIEW ANY DEFINITION", missing);
        var jobs = Perm(r, 6, "SELECT on msdb.dbo.sysjobs", missing) & Perm(r, 7, "SELECT on msdb.dbo.sysjobhistory", missing)
            & Perm(r, 8, "SELECT on msdb.dbo.sysjobsteps", missing) & Perm(r, 9, "SELECT on msdb.dbo.sysschedules", missing);
        var backups = Perm(r, 10, "SELECT on msdb.dbo.backupset", missing) & Perm(r, 11, "SELECT on msdb.dbo.backupmediafamily", missing);

        await r.NextResultAsync(cancellationToken).ConfigureAwait(false);
        var clock = new ServerClock(target.IsLocal, tz);
        var start = await r.ReadAsync(cancellationToken).ConfigureAwait(false) ? clock.ToUtc(DT(r, 0)) : DateTime.MinValue;

        await r.NextResultAsync(cancellationToken).ConfigureAwait(false);
        var databases = new List<SqlDatabaseRef>();
        var noAccess = new List<string>();
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var id = I(r, 0);
            var name = S(r, 1);
            if (NI(r, 2) == 1)
            {
                databases.Add(new SqlDatabaseRef(id, name, id <= 4, B(r, 3)));
            }
            else if (id > 4)
            {
                noAccess.Add(name);
            }
        }

        return new SqlProbe(version, MajorVersion(version), login, tz, start, errorLog, viewServerState, jobs, backups, missing, noAccess, databases);
    }

    public async Task<IReadOnlyList<WaitRow>> ReadWaitsAsync(SqlInstanceTarget target, CancellationToken cancellationToken)
    {
        const string Sql = Prelude + "SELECT wait_type, waiting_tasks_count, wait_time_ms, signal_wait_time_ms FROM sys.dm_os_wait_stats WHERE wait_time_ms > 0;";
        return await QueryAsync(target, null, Sql, r => new WaitRow(S(r, 0), L(r, 1), L(r, 2), L(r, 3)), cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<CounterRow>> ReadCountersAsync(SqlInstanceTarget target, CancellationToken cancellationToken)
    {
        var names = string.Join(", ", SqlCounterSampler.CounterNames.Select(n => "N'" + n.Replace("'", "''", StringComparison.Ordinal) + "'"));
        var sql = Prelude + "SELECT RTRIM(object_name), RTRIM(counter_name), RTRIM(instance_name), cntr_value, cntr_type FROM sys.dm_os_performance_counters WHERE counter_name IN (" + names + ");";
        return await QueryAsync(target, null, sql,
            r => new CounterRow(SqlCounterSampler.ObjectWithoutPrefix(S(r, 0)), S(r, 1), S(r, 2), L(r, 3), I(r, 4)), cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RawRequest>> ReadRequestsAsync(SqlInstanceTarget target, int longRunningMs, CancellationToken cancellationToken)
    {
        // Active requests that are long-running, blocked or blocking, plus idle sessions that block others (open transaction).
        const string Sql = Prelude + """
            DECLARE @blockers TABLE (session_id int PRIMARY KEY);
            INSERT @blockers SELECT DISTINCT blocking_session_id FROM sys.dm_exec_requests WHERE blocking_session_id > 0;
            SELECT r.session_id, DB_NAME(r.database_id), r.status, r.command, r.wait_type, r.wait_time, NULLIF(r.blocking_session_id, 0),
                   r.cpu_time, r.total_elapsed_time, r.logical_reads, r.writes, r.dop, mg.granted_memory_kb, r.query_hash,
                   SUBSTRING(t.text, r.statement_start_offset / 2 + 1,
                       (CASE WHEN r.statement_end_offset = -1 THEN DATALENGTH(t.text) ELSE r.statement_end_offset END - r.statement_start_offset) / 2 + 1),
                   OBJECT_NAME(t.objectid, t.dbid), s.host_name, s.program_name, s.login_name, r.open_transaction_count
            FROM sys.dm_exec_requests r
            JOIN sys.dm_exec_sessions s ON s.session_id = r.session_id
            LEFT JOIN sys.dm_exec_query_memory_grants mg ON mg.session_id = r.session_id AND mg.request_id = r.request_id
            OUTER APPLY sys.dm_exec_sql_text(r.sql_handle) t
            WHERE r.session_id <> @@SPID AND s.is_user_process = 1
              AND (r.wait_type IS NULL OR r.wait_type NOT IN ('WAITFOR', 'BROKER_RECEIVE_WAITFOR', 'SP_SERVER_DIAGNOSTICS_SLEEP', 'XE_LIVE_TARGET_TVF', 'TRACEWRITE'))
              AND (r.total_elapsed_time >= @long OR r.blocking_session_id > 0 OR r.session_id IN (SELECT session_id FROM @blockers))
            UNION ALL
            SELECT s.session_id, DB_NAME(s.database_id), s.status, NULL, NULL, 0, NULL, s.cpu_time,
                   DATEDIFF_BIG(MILLISECOND, s.last_request_end_time, SYSDATETIME()), s.logical_reads, s.writes, NULL, NULL, NULL,
                   t.text, OBJECT_NAME(t.objectid, t.dbid), s.host_name, s.program_name, s.login_name, s.open_transaction_count
            FROM sys.dm_exec_sessions s
            LEFT JOIN sys.dm_exec_connections c ON c.session_id = s.session_id
            OUTER APPLY sys.dm_exec_sql_text(c.most_recent_sql_handle) t
            WHERE s.session_id IN (SELECT session_id FROM @blockers)
              AND NOT EXISTS (SELECT 1 FROM sys.dm_exec_requests r2 WHERE r2.session_id = s.session_id);
            """;
        return await QueryAsync(target, null, Sql, r => new RawRequest(
                I(r, 0), NS(r, 1), S(r, 2), NS(r, 3), NS(r, 4), NL(r, 5) ?? 0, NI(r, 6), NL(r, 7) ?? 0, NL(r, 8) ?? 0, NL(r, 9) ?? 0,
                NL(r, 10) ?? 0, NI(r, 11), NL(r, 12), Hash(r, 13), NS(r, 14), NS(r, 15), NS(r, 16), NS(r, 17), NS(r, 18), NI(r, 19)),
            cancellationToken, p => p.AddWithValue("@long", longRunningMs)).ConfigureAwait(false);
    }

    public async Task<SqlMemoryPayload> ReadMemoryAsync(SqlInstanceTarget target, DateTime nowUtc, CancellationToken cancellationToken)
    {
        const string Sql = Prelude + """
            SELECT (SELECT CONVERT(bigint, value_in_use) FROM sys.configurations WHERE name = 'max server memory (MB)'),
                   (SELECT CONVERT(bigint, value_in_use) FROM sys.configurations WHERE name = 'min server memory (MB)'),
                   COALESCE((SELECT TOP (1) cntr_value FROM sys.dm_os_performance_counters WHERE counter_name = 'Total Server Memory (KB)'), (SELECT committed_kb FROM sys.dm_os_sys_info)),
                   COALESCE((SELECT TOP (1) cntr_value FROM sys.dm_os_performance_counters WHERE counter_name = 'Target Server Memory (KB)'), (SELECT committed_target_kb FROM sys.dm_os_sys_info)),
                   pm.physical_memory_in_use_kb, pm.locked_page_allocations_kb, pm.process_physical_memory_low,
                   sm.total_physical_memory_kb, sm.available_physical_memory_kb, sm.system_memory_state_desc
            FROM sys.dm_os_process_memory pm CROSS JOIN sys.dm_os_sys_memory sm;
            SELECT TOP (10) type, SUM(pages_kb) FROM sys.dm_os_memory_clerks GROUP BY type ORDER BY SUM(pages_kb) DESC;
            """;
        await using var c = await OpenAsync(target, null, cancellationToken).ConfigureAwait(false);
        await using var cmd = Command(c, Sql, O.CommandTimeoutSeconds);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await r.ReadAsync(cancellationToken).ConfigureAwait(false);
        var m = (Max: NL(r, 0), Min: NL(r, 1), Total: NL(r, 2) ?? 0, Target: NL(r, 3) ?? 0, InUse: NL(r, 4), Locked: NL(r, 5), Low: NB(r, 6),
            Phys: NL(r, 7), Avail: NL(r, 8), State: NS(r, 9));
        await r.NextResultAsync(cancellationToken).ConfigureAwait(false);
        var clerks = new List<SqlMemoryClerk>();
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            clerks.Add(new SqlMemoryClerk(S(r, 0), L(r, 1)));
        }

        return new SqlMemoryPayload(target.Name, nowUtc, m.Max, m.Min, m.Total, m.Target, m.InUse, m.Locked, m.Low, m.Phys, m.Avail, m.State, clerks);
    }

    public async Task<PlanCacheSnapshot> ReadPlanCacheAsync(SqlInstanceTarget target, int maxRows, CancellationToken cancellationToken)
    {
        const string Sql = Prelude + """
            SELECT SYSDATETIME();
            SELECT TOP (@max) plan_handle, statement_start_offset, statement_end_offset, query_hash, query_plan_hash, creation_time,
                   execution_count, total_worker_time, total_elapsed_time, max_elapsed_time, total_logical_reads, total_physical_reads,
                   total_logical_writes
            FROM sys.dm_exec_query_stats ORDER BY total_worker_time DESC;
            """;
        await using var c = await OpenAsync(target, null, cancellationToken).ConfigureAwait(false);
        await using var cmd = Command(c, Sql, O.CommandTimeoutSeconds);
        cmd.Parameters.AddWithValue("@max", maxRows);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await r.ReadAsync(cancellationToken).ConfigureAwait(false);
        var now = DT(r, 0);
        await r.NextResultAsync(cancellationToken).ConfigureAwait(false);
        var rows = new List<PlanCacheRow>();
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var handle = Hash(r, 0)!;
            var start = I(r, 1);
            var end = I(r, 2);
            rows.Add(new PlanCacheRow(string.Create(CultureInfo.InvariantCulture, $"{handle}:{start}:{end}"), handle, start, end, Hash(r, 3) ?? "0x",
                Hash(r, 4), DT(r, 5), L(r, 6), L(r, 7), L(r, 8), L(r, 9), L(r, 10), L(r, 11), L(r, 12)));
        }

        return new PlanCacheSnapshot(now, rows);
    }

    public async Task<IReadOnlyList<StatementText>> ReadStatementTextsAsync(SqlInstanceTarget target, IReadOnlyList<PlanCacheRow> rows,
        CancellationToken cancellationToken)
    {
        const string Sql = Prelude + """
            SELECT DB_NAME(t.dbid), OBJECT_NAME(t.objectid, t.dbid),
                   SUBSTRING(t.text, @s / 2 + 1, (CASE WHEN @e = -1 THEN DATALENGTH(t.text) ELSE @e END - @s) / 2 + 1)
            FROM sys.dm_exec_sql_text(@h) t;
            """;
        var result = new List<StatementText>(rows.Count);
        await using var c = await OpenAsync(target, null, cancellationToken).ConfigureAwait(false);
        foreach (var row in rows)
        {
            await using var cmd = Command(c, Sql, O.CommandTimeoutSeconds);
            cmd.Parameters.Add("@h", SqlDbType.VarBinary, 64).Value = Convert.FromHexString(row.PlanHandle.AsSpan(2));
            cmd.Parameters.AddWithValue("@s", row.StatementStart);
            cmd.Parameters.AddWithValue("@e", row.StatementEnd);
            await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            result.Add(await r.ReadAsync(cancellationToken).ConfigureAwait(false)
                ? new StatementText(row.Key, NS(r, 0), NS(r, 1), NS(r, 2))
                : new StatementText(row.Key, null, null, null));
        }

        return result;
    }

    public async Task<IReadOnlyList<QueryStoreRow>> ReadQueryStoreAsync(SqlInstanceTarget target, string database, DateTimeOffset fromUtc,
        DateTimeOffset toUtc, int maxRows, CancellationToken cancellationToken)
    {
        const string Sql = Prelude + """
            WITH agg AS (
                SELECT q.query_hash, MAX(p.query_plan_hash) AS plan_hash, MIN(q.query_id) AS query_id, MAX(q.object_id) AS object_id,
                       SUM(rs.count_executions) AS execs,
                       SUM(rs.avg_cpu_time * rs.count_executions) / 1000.0 AS cpu_ms,
                       SUM(rs.avg_duration * rs.count_executions) / 1000.0 AS duration_ms,
                       MAX(rs.max_duration) / 1000.0 AS max_duration_ms,
                       SUM(rs.avg_logical_io_reads * rs.count_executions) AS reads,
                       SUM(rs.avg_physical_io_reads * rs.count_executions) AS physical_reads,
                       SUM(rs.avg_logical_io_writes * rs.count_executions) AS writes
                FROM sys.query_store_runtime_stats rs
                JOIN sys.query_store_runtime_stats_interval i ON i.runtime_stats_interval_id = rs.runtime_stats_interval_id
                JOIN sys.query_store_plan p ON p.plan_id = rs.plan_id
                JOIN sys.query_store_query q ON q.query_id = p.query_id
                WHERE i.start_time >= @from AND i.start_time < @to
                GROUP BY q.query_hash)
            SELECT TOP (@max) a.query_hash, a.plan_hash, a.query_id, qt.query_sql_text, OBJECT_NAME(a.object_id), a.execs, a.cpu_ms,
                   a.duration_ms, a.max_duration_ms, a.reads, a.physical_reads, a.writes
            FROM agg a
            JOIN sys.query_store_query q ON q.query_id = a.query_id
            JOIN sys.query_store_query_text qt ON qt.query_text_id = q.query_text_id
            ORDER BY a.cpu_ms DESC;
            """;
        return await QueryAsync(target, database, Sql, r => new QueryStoreRow(Hash(r, 0) ?? "0x", Hash(r, 1), L(r, 2), NS(r, 3), NS(r, 4), L(r, 5),
                D(r, 6), D(r, 7), D(r, 8), L(r, 9), L(r, 10), L(r, 11)), cancellationToken,
            p =>
            {
                p.Add("@from", SqlDbType.DateTimeOffset).Value = fromUtc;
                p.Add("@to", SqlDbType.DateTimeOffset).Value = toUtc;
                p.AddWithValue("@max", maxRows);
            }).ConfigureAwait(false);
    }

    public async Task<SqlConfigPayload> ReadConfigAsync(SqlInstanceTarget target, SqlProbe probe, ServerClock clock, DateTime nowUtc,
        CancellationToken cancellationToken)
    {
        var names = string.Join(", ", ConfigurationNames.Select(n => "N'" + n.Replace("'", "''", StringComparison.Ordinal) + "'"));
        var sql = Prelude + """
            SELECT CONVERT(nvarchar(256), SERVERPROPERTY('ServerName')), CONVERT(nvarchar(128), SERVERPROPERTY('ProductVersion')),
                   CONVERT(nvarchar(128), SERVERPROPERTY('ProductLevel')), CONVERT(nvarchar(128), SERVERPROPERTY('ProductUpdateLevel')),
                   CONVERT(nvarchar(128), SERVERPROPERTY('Edition')), CONVERT(nvarchar(128), SERVERPROPERTY('Collation')),
                   CONVERT(int, SERVERPROPERTY('IsClustered')), CONVERT(int, SERVERPROPERTY('IsHadrEnabled')), cpu_count, physical_memory_kb
            FROM sys.dm_os_sys_info;
            SELECT name, CONVERT(bigint, value), CONVERT(bigint, value_in_use) FROM sys.configurations WHERE name IN (
            """ + names + """
            ) ORDER BY name;
            SELECT database_id, name, state_desc, recovery_model_desc, compatibility_level, is_read_only, is_auto_shrink_on, is_auto_close_on,
                   page_verify_option_desc, create_date, is_query_store_on
            FROM sys.databases ORDER BY name;
            SELECT database_id, name, type_desc, physical_name, CONVERT(bigint, size), CONVERT(bigint, max_size), CONVERT(bigint, growth), is_percent_growth
            FROM sys.master_files WHERE type IN (0, 1) ORDER BY database_id, file_id;
            """;
        await using var c = await OpenAsync(target, null, cancellationToken).ConfigureAwait(false);
        string serverName, version, level, edition;
        string? update, collation;
        bool? clustered, hadr;
        int cpus;
        long memKb;
        var configs = new List<SqlConfigValue>();
        var dbs = new List<(int Id, string Name, string State, string Recovery, int Compat, bool Ro, bool Shrink, bool Close, string? Verify, DateTime Created, bool Qs)>();
        var files = new Dictionary<int, List<SqlFileInfo>>();
        await using (var cmd = Command(c, sql, O.CommandTimeoutSeconds))
        {
            await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await r.ReadAsync(cancellationToken).ConfigureAwait(false);
            (serverName, version, level, update, edition, collation) = (S(r, 0), S(r, 1), S(r, 2), NS(r, 3), S(r, 4), NS(r, 5));
            (clustered, hadr, cpus, memKb) = (NI(r, 6) is { } cl ? cl == 1 : null, NI(r, 7) is { } h ? h == 1 : null, I(r, 8), L(r, 9));

            await r.NextResultAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                configs.Add(new SqlConfigValue(S(r, 0), L(r, 1), L(r, 2)));
            }

            await r.NextResultAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                dbs.Add((I(r, 0), S(r, 1), S(r, 2), S(r, 3), I(r, 4), B(r, 5), B(r, 6), B(r, 7), NS(r, 8), DT(r, 9), B(r, 10)));
            }

            await r.NextResultAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var id = I(r, 0);
                var maxSize = L(r, 5);
                var growth = L(r, 6);
                var percent = B(r, 7);
                if (!files.TryGetValue(id, out var list))
                {
                    files[id] = list = [];
                }

                list.Add(new SqlFileInfo(S(r, 1), S(r, 2), S(r, 3), L(r, 4) * 8 / 1024, maxSize < 0 ? null : maxSize * 8 / 1024,
                    percent ? null : growth * 8 / 1024, percent ? (int)growth : null));
            }
        }

        // Actual Query Store state needs the database itself; databases without access keep the sys.databases flag.
        var readable = probe.Databases.Select(d => d.Name).ToHashSet(StringComparer.Ordinal);
        var databases = new List<SqlDatabaseInfo>(dbs.Count);
        foreach (var d in dbs)
        {
            string? qs = d.Qs ? "ON" : "OFF";
            if (d.Id > 4 && d.State == "ONLINE" && readable.Contains(d.Name))
            {
                qs = await QueryStoreStateAsync(c, d.Name, cancellationToken).ConfigureAwait(false) ?? qs;
            }

            databases.Add(new SqlDatabaseInfo(d.Id, d.Name, d.State, d.Recovery, d.Compat, d.Id <= 4, d.Ro, d.Shrink, d.Close, d.Verify,
                d.Id <= 4 ? null : qs, clock.ToUtc(d.Created), files.GetValueOrDefault(d.Id) ?? []));
        }

        var tempdbDataFiles = files.GetValueOrDefault(2)?.Count(f => f.Type == "ROWS") ?? 0;
        return new SqlConfigPayload(target.Name, nowUtc, serverName, version, level, update, edition, MajorVersion(version), probe.StartTimeUtc,
            cpus, memKb, collation, clustered, hadr, configs, databases, tempdbDataFiles);
    }

    public async Task<SqlJobsPayload> ReadJobsAsync(SqlInstanceTarget target, ServerClock clock, DateTime nowUtc, CancellationToken cancellationToken)
    {
        const string Sql = Prelude + """
            SELECT j.job_id, j.name, j.enabled, SUSER_SNAME(j.owner_sid), c.name, j.description,
                   CASE WHEN j.notify_level_email IN (2, 3) AND j.notify_email_operator_id <> 0 THEN 1 ELSE 0 END, j.date_created, j.date_modified
            FROM msdb.dbo.sysjobs j LEFT JOIN msdb.dbo.syscategories c ON c.category_id = j.category_id ORDER BY j.name;
            SELECT job_id, step_id, step_name, subsystem, database_name, command, on_success_action, on_success_step_id, on_fail_action, on_fail_step_id
            FROM msdb.dbo.sysjobsteps ORDER BY job_id, step_id;
            SELECT js.job_id, s.name, s.enabled, s.freq_type, s.freq_interval, s.freq_subday_type, s.freq_subday_interval, s.freq_relative_interval,
                   s.freq_recurrence_factor, s.active_start_date, s.active_start_time, s.active_end_time, js.next_run_date, js.next_run_time
            FROM msdb.dbo.sysjobschedules js JOIN msdb.dbo.sysschedules s ON s.schedule_id = js.schedule_id ORDER BY js.job_id, s.name;
            SELECT TOP (1) run_date, run_time FROM msdb.dbo.sysjobhistory ORDER BY instance_id;
            SELECT COUNT_BIG(*) FROM msdb.dbo.sysjobhistory;
            """;
        await using var c = await OpenAsync(target, null, cancellationToken).ConfigureAwait(false);
        await using var cmd = Command(c, Sql, O.CommandTimeoutSeconds);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        var jobs = new List<(string Id, string Name, bool Enabled, string? Owner, string? Category, string? Description, bool Notify, DateTime? Created, DateTime? Modified)>();
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            jobs.Add((G(r, 0), S(r, 1), B(r, 2), NS(r, 3), NS(r, 4), SqlAgentFormat.Truncate(NS(r, 5), 1000), B(r, 6), clock.ToUtc(NDT(r, 7)), clock.ToUtc(NDT(r, 8))));
        }

        await r.NextResultAsync(cancellationToken).ConfigureAwait(false);
        var steps = new Dictionary<string, List<SqlJobStep>>(StringComparer.Ordinal);
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            Add(steps, G(r, 0), new SqlJobStep(I(r, 1), S(r, 2), S(r, 3), NS(r, 4), SqlAgentFormat.MaskSecrets(NS(r, 5)),
                SqlAgentFormat.StepAction(I(r, 6), I(r, 7)), SqlAgentFormat.StepAction(I(r, 8), I(r, 9))));
        }

        await r.NextResultAsync(cancellationToken).ConfigureAwait(false);
        var schedules = new Dictionary<string, List<SqlJobSchedule>>(StringComparer.Ordinal);
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var description = SqlAgentFormat.ScheduleDescription(I(r, 3), I(r, 4), I(r, 5), I(r, 6), I(r, 7), I(r, 8), I(r, 9), I(r, 10), I(r, 11));
            Add(schedules, G(r, 0), new SqlJobSchedule(S(r, 1), B(r, 2), description, clock.ToUtc(SqlAgentFormat.AgentDateTime(I(r, 12), I(r, 13)))));
        }

        await r.NextResultAsync(cancellationToken).ConfigureAwait(false);
        var oldest = await r.ReadAsync(cancellationToken).ConfigureAwait(false) ? clock.ToUtc(SqlAgentFormat.AgentDateTime(I(r, 0), I(r, 1))) : null;
        await r.NextResultAsync(cancellationToken).ConfigureAwait(false);
        var count = await r.ReadAsync(cancellationToken).ConfigureAwait(false) ? L(r, 0) : 0;

        return new SqlJobsPayload(target.Name, nowUtc, oldest, count, jobs.Select(j => new SqlJob(j.Id, j.Name, j.Enabled, j.Owner, j.Category,
            j.Description, j.Notify, j.Created, j.Modified, steps.GetValueOrDefault(j.Id) ?? [], schedules.GetValueOrDefault(j.Id) ?? [])).ToList());
    }

    public async Task<IReadOnlyList<SqlJobRun>> ReadJobHistoryAsync(SqlInstanceTarget target, ServerClock clock, long sinceId, DateTime minServerLocal,
        int maxRows, CancellationToken cancellationToken)
    {
        const string Sql = Prelude + """
            SELECT TOP (@max) h.instance_id, h.job_id, j.name, h.step_id, h.step_name, h.run_date, h.run_time, h.run_duration, h.run_status,
                   NULLIF(h.sql_message_id, 0), NULLIF(h.sql_severity, 0), LEFT(h.message, 2000)
            FROM msdb.dbo.sysjobhistory h JOIN msdb.dbo.sysjobs j ON j.job_id = h.job_id
            WHERE h.instance_id > @since AND (@since > 0 OR h.run_date >= @minDate)
            ORDER BY h.instance_id;
            """;
        var minDate = minServerLocal.Year * 10000 + minServerLocal.Month * 100 + minServerLocal.Day;
        return await QueryAsync(target, null, Sql, r => new SqlJobRun(L(r, 0), G(r, 1), S(r, 2), I(r, 3), S(r, 4),
                clock.ToUtc(SqlAgentFormat.AgentDateTime(I(r, 5), I(r, 6))) ?? DateTime.MinValue, SqlAgentFormat.DurationSeconds(I(r, 7)),
                SqlAgentFormat.RunStatus(I(r, 8)), NI(r, 9), NI(r, 10), SqlAgentFormat.MaskSecrets(NS(r, 11), 2000)),
            cancellationToken, p =>
            {
                p.AddWithValue("@max", maxRows);
                p.AddWithValue("@since", (int)Math.Min(sinceId, int.MaxValue));
                p.AddWithValue("@minDate", minDate);
            }).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SqlBackup>> ReadBackupsAsync(SqlInstanceTarget target, ServerClock clock, int tzOffsetMinutes, long sinceId,
        DateTime minServerLocal, int maxRows, CancellationToken cancellationToken)
    {
        const string Sql = Prelude + """
            SELECT TOP (@max) b.backup_set_id, b.database_name, b.type, b.backup_start_date, b.backup_finish_date, b.time_zone,
                   CONVERT(bigint, b.backup_size), CONVERT(bigint, b.compressed_backup_size), b.is_copy_only, b.is_snapshot, b.recovery_model,
                   (SELECT TOP (1) m.device_type FROM msdb.dbo.backupmediafamily m WHERE m.media_set_id = b.media_set_id)
            FROM msdb.dbo.backupset b
            WHERE b.backup_set_id > @since AND b.backup_finish_date IS NOT NULL AND (@since > 0 OR b.backup_finish_date >= @min)
            ORDER BY b.backup_set_id;
            """;
        return await QueryAsync(target, null, Sql, r =>
            {
                var zone = NI(r, 5);
                DateTime Utc(DateTime local) => zone is { } z and not 127 ? DateTime.SpecifyKind(local.AddMinutes(-z * 15), DateTimeKind.Utc) : clock.ToUtc(local);
                return new SqlBackup(L(r, 0), S(r, 1), BackupType(S(r, 2)), Utc(DT(r, 3)), Utc(DT(r, 4)), NL(r, 6) ?? 0, NL(r, 7), B(r, 8), B(r, 9),
                    DeviceType(NI(r, 11)), NS(r, 10));
            }, cancellationToken, p =>
            {
                p.AddWithValue("@max", maxRows);
                p.AddWithValue("@since", (int)Math.Min(sinceId, int.MaxValue));
                p.Add("@min", SqlDbType.DateTime).Value = minServerLocal;
            }).ConfigureAwait(false);
    }

    public async Task<SqlIndexesPayload> ReadIndexesAsync(SqlInstanceTarget target, ServerClock clock, string database, DateTime startUtc, DateTime nowUtc,
        CancellationToken cancellationToken)
    {
        const string Sql = Prelude + """
            SELECT s.name, o.name, i.index_id, i.name, i.type_desc, i.is_unique, i.is_primary_key, i.is_disabled, i.filter_definition,
                   ISNULL(STUFF((SELECT N', ' + c.name + CASE WHEN ic.is_descending_key = 1 THEN N' DESC' ELSE N'' END
                                 FROM sys.index_columns ic JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                                 WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0 AND ic.key_ordinal > 0
                                 ORDER BY ic.key_ordinal FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 2, N''), N''),
                   STUFF((SELECT N', ' + c.name
                          FROM sys.index_columns ic JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                          WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 1
                          ORDER BY c.name FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 2, N''),
                   ISNULL(ps.row_count, 0), ISNULL(ps.used_kb, 0),
                   ISNULL(us.user_seeks, 0), ISNULL(us.user_scans, 0), ISNULL(us.user_lookups, 0), ISNULL(us.user_updates, 0),
                   us.last_user_seek, us.last_user_scan, us.last_user_lookup, us.last_user_update
            FROM sys.indexes i
            JOIN sys.objects o ON o.object_id = i.object_id
            JOIN sys.schemas s ON s.schema_id = o.schema_id
            OUTER APPLY (SELECT SUM(p.row_count) AS row_count, SUM(p.used_page_count) * 8 AS used_kb
                         FROM sys.dm_db_partition_stats p WHERE p.object_id = i.object_id AND p.index_id = i.index_id) ps
            LEFT JOIN sys.dm_db_index_usage_stats us ON us.database_id = DB_ID() AND us.object_id = i.object_id AND us.index_id = i.index_id
            WHERE o.type = 'U' AND o.is_ms_shipped = 0 AND i.is_hypothetical = 0
            ORDER BY s.name, o.name, i.index_id;
            SELECT OBJECT_SCHEMA_NAME(d.object_id), OBJECT_NAME(d.object_id), d.equality_columns, d.inequality_columns, d.included_columns,
                   gs.user_seeks, gs.user_scans, gs.avg_total_user_cost, gs.avg_user_impact, gs.last_user_seek
            FROM sys.dm_db_missing_index_details d
            JOIN sys.dm_db_missing_index_groups g ON g.index_handle = d.index_handle
            JOIN sys.dm_db_missing_index_group_stats gs ON gs.group_handle = g.index_group_handle
            WHERE d.database_id = DB_ID()
            ORDER BY gs.avg_total_user_cost * gs.avg_user_impact * (gs.user_seeks + gs.user_scans) DESC;
            """;
        await using var c = await OpenAsync(target, database, cancellationToken).ConfigureAwait(false);
        await using var cmd = Command(c, Sql, O.MaintenanceCommandTimeoutSeconds);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var indexes = new List<SqlIndexInfo>();
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            DateTime?[] reads = [NDT(r, 17), NDT(r, 18), NDT(r, 19)];
            var lastRead = reads.Where(d => d.HasValue).DefaultIfEmpty(null).Max();
            indexes.Add(new SqlIndexInfo(S(r, 0), S(r, 1), I(r, 2), NS(r, 3), S(r, 4), B(r, 5), B(r, 6), B(r, 7), NS(r, 8), S(r, 9), NS(r, 10),
                L(r, 11), L(r, 12), L(r, 13), L(r, 14), L(r, 15), L(r, 16), clock.ToUtc(lastRead), clock.ToUtc(NDT(r, 20))));
        }

        await r.NextResultAsync(cancellationToken).ConfigureAwait(false);
        var missing = new List<SqlMissingIndex>();
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false) && missing.Count < 500)
        {
            missing.Add(new SqlMissingIndex(NS(r, 0) ?? "?", NS(r, 1) ?? "?", NS(r, 2), NS(r, 3), NS(r, 4), L(r, 5), L(r, 6), D(r, 7), D(r, 8),
                clock.ToUtc(NDT(r, 9))));
        }

        return new SqlIndexesPayload(target.Name, database, nowUtc, startUtc, indexes, missing);
    }

    public async Task<IReadOnlyList<SqlFragmentation>> ReadFragmentationAsync(SqlInstanceTarget target, string database, int minPages,
        int heapDetailedMaxPages, CancellationToken cancellationToken)
    {
        const string Indexes = Prelude + """
            SELECT OBJECT_SCHEMA_NAME(ps.object_id), OBJECT_NAME(ps.object_id), ps.index_id, i.name, ps.partition_number,
                   ps.avg_fragmentation_in_percent, ps.page_count
            FROM sys.dm_db_index_physical_stats(DB_ID(), NULL, NULL, NULL, 'LIMITED') ps
            JOIN sys.indexes i ON i.object_id = ps.object_id AND i.index_id = ps.index_id
            JOIN sys.objects o ON o.object_id = ps.object_id
            WHERE ps.index_id > 0 AND ps.alloc_unit_type_desc = 'IN_ROW_DATA' AND ps.page_count >= @min AND o.type = 'U' AND o.is_ms_shipped = 0;
            SELECT p.object_id, SUM(p.used_page_count)
            FROM sys.dm_db_partition_stats p JOIN sys.objects o ON o.object_id = p.object_id
            WHERE p.index_id = 0 AND o.type = 'U' AND o.is_ms_shipped = 0
            GROUP BY p.object_id HAVING SUM(p.used_page_count) >= 128;
            """;
        const string Heap = Prelude + """
            SELECT OBJECT_SCHEMA_NAME(@obj), OBJECT_NAME(@obj), partition_number, page_count, record_count, forwarded_record_count
            FROM sys.dm_db_index_physical_stats(DB_ID(), @obj, 0, NULL, @mode) WHERE alloc_unit_type_desc = 'IN_ROW_DATA';
            """;
        var rows = new List<SqlFragmentation>();
        var heaps = new List<(int ObjectId, long Pages)>();
        await using var c = await OpenAsync(target, database, cancellationToken).ConfigureAwait(false);
        await using (var cmd = Command(c, Indexes, O.MaintenanceCommandTimeoutSeconds))
        {
            cmd.Parameters.AddWithValue("@min", minPages);
            await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(new SqlFragmentation(NS(r, 0) ?? "?", NS(r, 1) ?? "?", I(r, 2), NS(r, 3), I(r, 4), "LIMITED", D(r, 5), L(r, 6), null, null));
            }

            await r.NextResultAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                heaps.Add((I(r, 0), L(r, 1)));
            }
        }

        foreach (var (objectId, pages) in heaps)
        {
            var mode = pages <= heapDetailedMaxPages ? "DETAILED" : "SAMPLED";
            await using var cmd = Command(c, Heap, O.MaintenanceCommandTimeoutSeconds);
            cmd.Parameters.AddWithValue("@obj", objectId);
            cmd.Parameters.AddWithValue("@mode", mode);
            await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(new SqlFragmentation(NS(r, 0) ?? "?", NS(r, 1) ?? "?", 0, null, I(r, 2), mode, 0, L(r, 3), NL(r, 4), NL(r, 5)));
            }
        }

        return rows;
    }

    // ----- helpers -----

    internal static int MajorVersion(string version) =>
        int.TryParse(version.Split('.')[0], NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : 0;

    internal static string BackupType(string code) => code switch
    {
        "D" => "Full",
        "I" => "Differential",
        "L" => "Log",
        "F" => "File",
        "G" => "FileDifferential",
        "P" => "Partial",
        "Q" => "PartialDifferential",
        _ => code,
    };

    internal static string? DeviceType(int? code) => code switch
    {
        2 or 102 => "Disk",
        5 or 105 => "Tape",
        7 or 107 => "Virtual",
        9 => "Url",
        null => null,
        _ => "Other",
    };

    private async Task<SqlConnection> OpenAsync(SqlInstanceTarget target, string? database, CancellationToken cancellationToken)
    {
        var c = new SqlConnection(SqlTarget.ConnectionString(target.Options, Math.Min(15, O.CommandTimeoutSeconds)));
        try
        {
            await c.OpenAsync(cancellationToken).ConfigureAwait(false);
            if (database is not null)
            {
                await c.ChangeDatabaseAsync(database, cancellationToken).ConfigureAwait(false);
            }

            return c;
        }
        catch
        {
            await c.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<CommandLogRead> ReadCommandLogAsync(SqlInstanceTarget target, ServerClock clock, string database, long sinceId,
        DateTime minServerLocal, int maxRows, CancellationToken cancellationToken)
    {
        const string Probe = Prelude + """
            SELECT CASE WHEN OBJECT_ID(N'dbo.CommandLog', N'U') IS NULL THEN 0
                        WHEN HAS_PERMS_BY_NAME(N'dbo.CommandLog', N'OBJECT', N'SELECT') = 1 THEN 2 ELSE 1 END;
            """;
        const string Sql = Prelude + """
            SELECT TOP (@max) ID, DatabaseName, SchemaName, ObjectName, IndexName, CommandType,
                   CASE WHEN CommandType = N'ALTER_INDEX' AND Command LIKE N'% REBUILD%' THEN N'REBUILD'
                        WHEN CommandType = N'ALTER_INDEX' AND Command LIKE N'% REORGANIZE%' THEN N'REORGANIZE' END,
                   StartTime, EndTime, ErrorNumber, LEFT(ErrorMessage, 2000),
                   ExtendedInfo.value('(ExtendedInfo/PageCount)[1]', 'bigint'), ExtendedInfo.value('(ExtendedInfo/Fragmentation)[1]', 'float')
            FROM dbo.CommandLog
            WHERE ID > @since AND (@since > 0 OR StartTime >= @min)
            ORDER BY ID;
            """;
        try
        {
            var access = (CommandLogAccess)(await QueryAsync(target, database, Probe, r => I(r, 0), cancellationToken).ConfigureAwait(false)).Single();
            if (access != CommandLogAccess.Readable)
            {
                return new CommandLogRead(access, []);
            }
        }
        catch (SqlException)
        {
            // The login has no user in this database (or it is offline): the same as no permission.
            return new CommandLogRead(CommandLogAccess.NoPermission, []);
        }

        var rows = await QueryAsync(target, database, Sql, r => new SqlMaintenanceCommand(L(r, 0), NS(r, 1), NS(r, 2), NS(r, 3), NS(r, 4), S(r, 5), NS(r, 6),
                clock.ToUtc(DT(r, 7)), clock.ToUtc(NDT(r, 8)), NI(r, 9), SqlAgentFormat.MaskSecrets(NS(r, 10), 2000), NL(r, 11),
                r.IsDBNull(12) ? null : D(r, 12)),
            cancellationToken, p =>
            {
                p.AddWithValue("@max", maxRows);
                p.AddWithValue("@since", sinceId);
                p.Add("@min", SqlDbType.DateTime2).Value = minServerLocal;
            }).ConfigureAwait(false);
        return new CommandLogRead(CommandLogAccess.Readable, rows);
    }

    private async Task<IReadOnlyList<T>> QueryAsync<T>(SqlInstanceTarget target, string? database, string sql, Func<DbDataReader, T> map,
        CancellationToken cancellationToken, Action<SqlParameterCollection>? parameters = null)
    {
        await using var c = await OpenAsync(target, database, cancellationToken).ConfigureAwait(false);
        await using var cmd = Command(c, sql, O.CommandTimeoutSeconds);
        parameters?.Invoke(cmd.Parameters);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var list = new List<T>();
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(map(r));
        }

        return list;
    }

    private static async Task<string?> QueryStoreStateAsync(SqlConnection c, string database, CancellationToken cancellationToken)
    {
        var sql = Prelude + "SELECT actual_state_desc FROM " + QuoteName(database) + ".sys.database_query_store_options;";
        try
        {
            await using var cmd = Command(c, sql, 15);
            return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        }
        catch (SqlException)
        {
            return null; // No access to the database after all, or it went offline: keep the sys.databases flag.
        }
    }

#pragma warning disable CA2100 // SQL text is built from constants and QUOTENAME-escaped identifiers only.
    private static SqlCommand Command(SqlConnection c, string sql, int timeoutSeconds) => new(sql, c) { CommandTimeout = timeoutSeconds };
#pragma warning restore CA2100

    internal static string QuoteName(string name) => "[" + name.Replace("]", "]]", StringComparison.Ordinal) + "]";

    private static bool Perm(DbDataReader r, int i, string name, List<string> missing)
    {
        var ok = NI(r, i) == 1;
        if (!ok)
        {
            missing.Add(name);
        }

        return ok;
    }

    private static void Add<T>(Dictionary<string, List<T>> map, string key, T value)
    {
        if (!map.TryGetValue(key, out var list))
        {
            map[key] = list = [];
        }

        list.Add(value);
    }

    private static string S(DbDataReader r, int i) => r.IsDBNull(i) ? string.Empty : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture)!;

    private static string? NS(DbDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture);

    private static long L(DbDataReader r, int i) => r.IsDBNull(i) ? 0 : Convert.ToInt64(r.GetValue(i), CultureInfo.InvariantCulture);

    private static long? NL(DbDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToInt64(r.GetValue(i), CultureInfo.InvariantCulture);

    private static int I(DbDataReader r, int i) => r.IsDBNull(i) ? 0 : Convert.ToInt32(r.GetValue(i), CultureInfo.InvariantCulture);

    private static int? NI(DbDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToInt32(r.GetValue(i), CultureInfo.InvariantCulture);

    private static double D(DbDataReader r, int i) => r.IsDBNull(i) ? 0 : Convert.ToDouble(r.GetValue(i), CultureInfo.InvariantCulture);

    private static bool B(DbDataReader r, int i) => !r.IsDBNull(i) && Convert.ToBoolean(r.GetValue(i), CultureInfo.InvariantCulture);

    private static bool? NB(DbDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToBoolean(r.GetValue(i), CultureInfo.InvariantCulture);

    private static DateTime DT(DbDataReader r, int i) => r.IsDBNull(i) ? DateTime.MinValue : r.GetDateTime(i);

    private static DateTime? NDT(DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetDateTime(i);

    private static string G(DbDataReader r, int i) => r.GetGuid(i).ToString("D");

    private static string? Hash(DbDataReader r, int i) => r.IsDBNull(i) ? null : SqlAgentFormat.Hex((byte[])r.GetValue(i));
}
