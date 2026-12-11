using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using DuckDB.NET.Data;
using SysLense.Contracts;
using SysLense.Contracts.Payloads;
using SysLense.Core.Timeline;

namespace SysLense.Server.Storage;

/// <summary>A wait type's total over a window.</summary>
internal sealed record SqlWaitTotal(string WaitType, long WaitMs, long SignalMs, long Tasks);

/// <summary>A query's totals over a window (by query hash).</summary>
internal sealed record SqlQuerySummary(
    string Source, string? Database, string QueryHash, string? Text, string? ObjectName, long Executions, double CpuMs, double DurationMs,
    double MaxDurationMs, long LogicalReads, long PhysicalReads)
{
    public double AvgDurationMs => Executions > 0 ? DurationMs / Executions : 0;
}

/// <summary>A stored request sample with its instance.</summary>
internal sealed record SqlRequestRow(string Instance, SqlRequestSample Sample);

/// <summary>A stored job run with its instance.</summary>
internal sealed record SqlJobRunRow(string Instance, SqlJobRun Run);

/// <summary>Latest backup of each type for one database.</summary>
internal sealed record SqlBackupSummary(string Instance, string Database, DateTime? LastFullUtc, DateTime? LastDiffUtc, DateTime? LastLogUtc, long? LastFullBytes);

/// <summary>A stored error log entry with its instance.</summary>
internal sealed record SqlErrorLogRow(string Instance, SqlErrorLogEntry Entry);

internal enum SqlQueryOrder
{
    Cpu,
    Duration,
    Reads,
    Executions,
}

/// <summary>SQL Server tables, retention and queries (Phase 4).</summary>
internal sealed partial class DuckDbStore
{
    private const string SqlSchema = """

        CREATE TABLE IF NOT EXISTS sql_waits (
            agent_id VARCHAR NOT NULL, instance VARCHAR NOT NULL, from_utc TIMESTAMP NOT NULL, to_utc TIMESTAMP NOT NULL,
            wait_type VARCHAR NOT NULL, wait_ms BIGINT NOT NULL, signal_ms BIGINT NOT NULL, tasks BIGINT NOT NULL);
        CREATE TABLE IF NOT EXISTS sql_requests (
            agent_id VARCHAR NOT NULL, instance VARCHAR NOT NULL, ts_utc TIMESTAMP NOT NULL, session_id INTEGER NOT NULL, database VARCHAR,
            status VARCHAR NOT NULL, command VARCHAR, wait_type VARCHAR, wait_ms BIGINT NOT NULL, blocking_session_id INTEGER,
            is_head_blocker BOOLEAN NOT NULL, cpu_ms BIGINT NOT NULL, elapsed_ms BIGINT NOT NULL, logical_reads BIGINT NOT NULL,
            writes BIGINT NOT NULL, dop INTEGER, granted_memory_kb BIGINT, query_hash VARCHAR, text_hash VARCHAR, statement_text VARCHAR,
            object_name VARCHAR, host_name VARCHAR, program_name VARCHAR, login_name VARCHAR, open_transactions INTEGER);
        CREATE TABLE IF NOT EXISTS sql_queries (
            agent_id VARCHAR NOT NULL, instance VARCHAR NOT NULL, from_utc TIMESTAMP NOT NULL, to_utc TIMESTAMP NOT NULL, source VARCHAR NOT NULL,
            database VARCHAR, query_hash VARCHAR NOT NULL, plan_hash VARCHAR, query_id BIGINT, text VARCHAR, object_name VARCHAR,
            executions BIGINT NOT NULL, cpu_ms DOUBLE NOT NULL, duration_ms DOUBLE NOT NULL, max_duration_ms DOUBLE NOT NULL,
            logical_reads BIGINT NOT NULL, physical_reads BIGINT NOT NULL, logical_writes BIGINT NOT NULL);
        CREATE TABLE IF NOT EXISTS sql_job_runs (
            agent_id VARCHAR NOT NULL, instance VARCHAR NOT NULL, history_id BIGINT NOT NULL, job_id VARCHAR NOT NULL, job_name VARCHAR NOT NULL,
            step_id INTEGER NOT NULL, step_name VARCHAR NOT NULL, start_utc TIMESTAMP NOT NULL, duration_s BIGINT NOT NULL, status VARCHAR NOT NULL,
            message_id INTEGER, severity INTEGER, message VARCHAR);
        CREATE TABLE IF NOT EXISTS sql_backups (
            agent_id VARCHAR NOT NULL, instance VARCHAR NOT NULL, backup_set_id BIGINT NOT NULL, database VARCHAR NOT NULL, type VARCHAR NOT NULL,
            start_utc TIMESTAMP NOT NULL, finish_utc TIMESTAMP NOT NULL, size_bytes BIGINT NOT NULL, compressed_bytes BIGINT,
            is_copy_only BOOLEAN NOT NULL, is_snapshot BOOLEAN NOT NULL, device_type VARCHAR, recovery_model VARCHAR);
        CREATE TABLE IF NOT EXISTS sql_errorlog (
            agent_id VARCHAR NOT NULL, instance VARCHAR NOT NULL, ts_utc TIMESTAMP NOT NULL, source VARCHAR NOT NULL, category VARCHAR NOT NULL,
            error_number INTEGER, severity INTEGER, text VARCHAR NOT NULL);
        CREATE TABLE IF NOT EXISTS sql_snapshots (
            agent_id VARCHAR NOT NULL, kind VARCHAR NOT NULL, instance VARCHAR NOT NULL, database VARCHAR NOT NULL, ts_utc TIMESTAMP NOT NULL,
            payload VARCHAR NOT NULL);
        CREATE TABLE IF NOT EXISTS sql_commandlog (
            agent_id VARCHAR NOT NULL, instance VARCHAR NOT NULL, source_db VARCHAR NOT NULL, id BIGINT NOT NULL, database VARCHAR,
            schema_name VARCHAR, object_name VARCHAR, index_name VARCHAR, command_type VARCHAR NOT NULL, operation VARCHAR,
            start_utc TIMESTAMP NOT NULL, end_utc TIMESTAMP, error_number INTEGER, error_message VARCHAR, page_count BIGINT,
            fragmentation_pct DOUBLE);
        """;

    /// <summary>
    /// Waits, job runs, backups, error log, maintenance commands and daily snapshots follow the metrics retention; request samples and the
    /// frequent memory/status snapshots follow the raw-sample retention; query statistics have their own.
    /// </summary>
    private static async Task<(long Metrics, long Raw, long Snapshots)> ApplySqlRetentionAsync(DuckDBConnection conn, DateTime metricsCutoff,
        DateTime rawCutoff, DateTime queryCutoff, CancellationToken cancellationToken)
    {
        long metrics = await ExecAsync(conn, "DELETE FROM sql_waits WHERE to_utc < $c;", cancellationToken, ("c", metricsCutoff)).ConfigureAwait(false);
        metrics += await ExecAsync(conn, "DELETE FROM sql_job_runs WHERE start_utc < $c;", cancellationToken, ("c", metricsCutoff)).ConfigureAwait(false);
        metrics += await ExecAsync(conn, "DELETE FROM sql_backups WHERE finish_utc < $c;", cancellationToken, ("c", metricsCutoff)).ConfigureAwait(false);
        metrics += await ExecAsync(conn, "DELETE FROM sql_errorlog WHERE ts_utc < $c;", cancellationToken, ("c", metricsCutoff)).ConfigureAwait(false);
        metrics += await ExecAsync(conn, "DELETE FROM sql_commandlog WHERE start_utc < $c;", cancellationToken, ("c", metricsCutoff)).ConfigureAwait(false);
        long raw = await ExecAsync(conn, "DELETE FROM sql_requests WHERE ts_utc < $c;", cancellationToken, ("c", rawCutoff)).ConfigureAwait(false);
        raw += await ExecAsync(conn, "DELETE FROM sql_queries WHERE to_utc < $c;", cancellationToken, ("c", queryCutoff)).ConfigureAwait(false);
        long snapshots = await ExecAsync(conn, "DELETE FROM sql_snapshots WHERE kind IN ('sql.memory', 'sql.status') AND ts_utc < $c;",
            cancellationToken, ("c", rawCutoff)).ConfigureAwait(false);
        snapshots += await ExecAsync(conn, "DELETE FROM sql_snapshots WHERE ts_utc < $c;", cancellationToken, ("c", metricsCutoff)).ConfigureAwait(false);
        return (metrics, raw, snapshots);
    }

    /// <summary>The latest snapshot of a kind (e.g. sql.config) for an instance (and database), or null.</summary>
    public async Task<T?> GetLatestSqlSnapshotAsync<T>(string agentId, string kind, string instance, string? database, JsonTypeInfo<T> type,
        CancellationToken cancellationToken)
        where T : class
    {
        await using var conn = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = Command(conn, """
            SELECT payload FROM sql_snapshots WHERE agent_id = $id AND kind = $kind AND instance = $inst AND database = $db
            ORDER BY ts_utc DESC LIMIT 1;
            """, ("id", agentId), ("kind", kind), ("inst", instance), ("db", database ?? string.Empty));
        return Parse(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string, type);
    }

    /// <summary>The latest status batch of the agent (all instances), or null if it never reported SQL Server.</summary>
    public Task<SqlStatusPayload?> GetLatestSqlStatusAsync(string agentId, CancellationToken cancellationToken) =>
        GetLatestSqlSnapshotAsync(agentId, BatchKinds.SqlStatus, string.Empty, null, ContractsJsonContext.Default.SqlStatusPayload, cancellationToken);

    /// <summary>Latest snapshot per database of a per-database kind (sql.indexes, sql.fragmentation) for an instance.</summary>
    public async Task<IReadOnlyList<T>> GetLatestSqlSnapshotsPerDatabaseAsync<T>(string agentId, string kind, string instance, JsonTypeInfo<T> type,
        CancellationToken cancellationToken)
        where T : class
    {
        await using var conn = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = Command(conn, """
            SELECT payload FROM sql_snapshots WHERE agent_id = $id AND kind = $kind AND instance = $inst
            QUALIFY ROW_NUMBER() OVER (PARTITION BY database ORDER BY ts_utc DESC) = 1
            ORDER BY database;
            """, ("id", agentId), ("kind", kind), ("inst", instance));
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var list = new List<T>();
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (Parse(r.GetString(0), type) is { } p)
            {
                list.Add(p);
            }
        }

        return list;
    }

    public async Task<IReadOnlyList<SqlWaitTotal>> GetSqlWaitTotalsAsync(string agentId, string instance, TimeRange range, int limit,
        CancellationToken cancellationToken)
    {
        await using var conn = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = Command(conn, """
            SELECT wait_type, SUM(wait_ms)::BIGINT AS w, SUM(signal_ms)::BIGINT, SUM(tasks)::BIGINT
            FROM sql_waits WHERE agent_id = $id AND instance = $inst AND to_utc > $from AND from_utc < $to
            GROUP BY wait_type ORDER BY w DESC LIMIT $n;
            """, ("id", agentId), ("inst", instance), ("from", range.FromUtc), ("to", range.ToUtc), ("n", (long)limit));
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var list = new List<SqlWaitTotal>();
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new SqlWaitTotal(r.GetString(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3)));
        }

        return list;
    }

    /// <summary>Top queries over a window. Query Store and plan cache rows are kept apart (they overlap).</summary>
    public async Task<IReadOnlyList<SqlQuerySummary>> GetSqlTopQueriesAsync(string agentId, string instance, TimeRange range, SqlQueryOrder order,
        int limit, CancellationToken cancellationToken)
    {
        var orderBy = order switch
        {
            SqlQueryOrder.Duration => "d",
            SqlQueryOrder.Reads => "lr",
            SqlQueryOrder.Executions => "e",
            _ => "c",
        };
        await using var conn = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = Command(conn, $"""
            SELECT source, database, query_hash, ANY_VALUE(text), ANY_VALUE(object_name), SUM(executions)::BIGINT AS e, SUM(cpu_ms) AS c,
                   SUM(duration_ms) AS d, MAX(max_duration_ms), SUM(logical_reads)::BIGINT AS lr, SUM(physical_reads)::BIGINT
            FROM sql_queries WHERE agent_id = $id AND instance = $inst AND to_utc > $from AND from_utc < $to
            GROUP BY source, database, query_hash ORDER BY {orderBy} DESC LIMIT $n;
            """, ("id", agentId), ("inst", instance), ("from", range.FromUtc), ("to", range.ToUtc), ("n", (long)limit));
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var list = new List<SqlQuerySummary>();
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new SqlQuerySummary(r.GetString(0), NullableString(r, 1), r.GetString(2), NullableString(r, 3), NullableString(r, 4), r.GetInt64(5),
                r.GetDouble(6), r.GetDouble(7), r.GetDouble(8), r.GetInt64(9), r.GetInt64(10)));
        }

        return list;
    }

    /// <summary>Blocked/blocking request samples (blocking = true) or the longest-running ones, newest first.</summary>
    public async Task<IReadOnlyList<SqlRequestRow>> GetSqlRequestsAsync(string agentId, string instance, TimeRange range, bool blocking, int limit,
        CancellationToken cancellationToken)
    {
        var filter = blocking ? "AND (blocking_session_id IS NOT NULL OR is_head_blocker)" : string.Empty;
        var order = blocking ? "ts_utc DESC" : "elapsed_ms DESC";
        await using var conn = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = Command(conn, $"""
            SELECT instance, ts_utc, session_id, database, status, command, wait_type, wait_ms, blocking_session_id, is_head_blocker, cpu_ms,
                   elapsed_ms, logical_reads, writes, dop, granted_memory_kb, query_hash, statement_text, text_hash, object_name, host_name,
                   program_name, login_name, open_transactions
            FROM sql_requests WHERE agent_id = $id AND instance = $inst AND ts_utc >= $from AND ts_utc < $to {filter}
            ORDER BY {order} LIMIT $n;
            """, ("id", agentId), ("inst", instance), ("from", range.FromUtc), ("to", range.ToUtc), ("n", (long)limit));
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var list = new List<SqlRequestRow>();
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new SqlRequestRow(r.GetString(0), new SqlRequestSample(Utc(r.GetDateTime(1)), r.GetInt32(2), NullableString(r, 3), r.GetString(4),
                NullableString(r, 5), NullableString(r, 6), r.GetInt64(7), NullableInt(r, 8), r.GetBoolean(9), r.GetInt64(10), r.GetInt64(11),
                r.GetInt64(12), r.GetInt64(13), NullableInt(r, 14), NullableLong(r, 15), NullableString(r, 16), NullableString(r, 17),
                NullableString(r, 18), NullableString(r, 19), NullableString(r, 20), NullableString(r, 21), NullableString(r, 22), NullableInt(r, 23))));
        }

        return list;
    }

    /// <summary>Job outcomes (step 0) and failed steps in the window, newest first.</summary>
    public async Task<IReadOnlyList<SqlJobRunRow>> GetSqlJobRunsAsync(string agentId, string instance, TimeRange range, int limit,
        CancellationToken cancellationToken)
    {
        await using var conn = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = Command(conn, """
            SELECT instance, history_id, job_id, job_name, step_id, step_name, start_utc, duration_s, status, message_id, severity, message
            FROM sql_job_runs WHERE agent_id = $id AND instance = $inst AND start_utc >= $from AND start_utc < $to
              AND (step_id = 0 OR status <> 'Succeeded')
            ORDER BY start_utc DESC, history_id DESC LIMIT $n;
            """, ("id", agentId), ("inst", instance), ("from", range.FromUtc), ("to", range.ToUtc), ("n", (long)limit));
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var list = new List<SqlJobRunRow>();
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new SqlJobRunRow(r.GetString(0), new SqlJobRun(r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetInt32(4), r.GetString(5),
                Utc(r.GetDateTime(6)), r.GetInt64(7), r.GetString(8), NullableInt(r, 9), NullableInt(r, 10), NullableString(r, 11))));
        }

        return list;
    }

    /// <summary>Per database, the latest full, differential and log backup ever ingested.</summary>
    public async Task<IReadOnlyList<SqlBackupSummary>> GetSqlBackupSummaryAsync(string agentId, string instance, CancellationToken cancellationToken)
    {
        await using var conn = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = Command(conn, """
            SELECT instance, database,
                   MAX(finish_utc) FILTER (WHERE type = 'Full' AND NOT is_copy_only),
                   MAX(finish_utc) FILTER (WHERE type = 'Differential'),
                   MAX(finish_utc) FILTER (WHERE type = 'Log'),
                   ARG_MAX(size_bytes, finish_utc) FILTER (WHERE type = 'Full' AND NOT is_copy_only)
            FROM sql_backups WHERE agent_id = $id AND instance = $inst
            GROUP BY instance, database ORDER BY database;
            """, ("id", agentId), ("inst", instance));
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var list = new List<SqlBackupSummary>();
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new SqlBackupSummary(r.GetString(0), r.GetString(1), NullableUtc(r, 2), NullableUtc(r, 3), NullableUtc(r, 4), NullableLong(r, 5)));
        }

        return list;
    }

    public async Task<IReadOnlyList<SqlErrorLogRow>> GetSqlErrorLogAsync(string agentId, string instance, TimeRange range, int limit,
        CancellationToken cancellationToken)
    {
        await using var conn = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = Command(conn, """
            SELECT instance, ts_utc, source, category, error_number, severity, text
            FROM sql_errorlog WHERE agent_id = $id AND instance = $inst AND ts_utc >= $from AND ts_utc < $to
            ORDER BY ts_utc DESC LIMIT $n;
            """, ("id", agentId), ("inst", instance), ("from", range.FromUtc), ("to", range.ToUtc), ("n", (long)limit));
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var list = new List<SqlErrorLogRow>();
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new SqlErrorLogRow(r.GetString(0), new SqlErrorLogEntry(Utc(r.GetDateTime(1)), r.GetString(2), r.GetString(3), NullableInt(r, 4),
                NullableInt(r, 5), r.GetString(6))));
        }

        return list;
    }

    private static T? Parse<T>(string? json, JsonTypeInfo<T> type)
        where T : class
    {
        if (json is null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(json, type);
        }
        catch (JsonException)
        {
            return null;
        }
    }

}
