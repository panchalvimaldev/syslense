using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using DuckDB.NET.Data;
using SysLense.Contracts;
using SysLense.Contracts.Payloads;
using SysLense.Core.Timeline;

namespace SysLense.Server.Storage;

/// <summary>Windows events of one category and level over a window.</summary>
internal sealed record WindowsEventCount(string Category, string Level, long Count, DateTime LastUtc);

/// <summary>Entry counts of one custom log source over a window.</summary>
internal sealed record AppLogTotals(string Source, long Total, long Warnings, long Errors, long Dropped);

/// <summary>A stored scheduled task run.</summary>
internal sealed record TaskRunRow(string Path, DateTime StartUtc, DateTime? EndUtc, int? Result, string? ResultText)
{
    public TimeSpan? Duration => EndUtc is { } end ? end - StartUtc : null;
}

/// <summary>Windows events, custom application logs and scheduled tasks (Phase 5).</summary>
internal sealed partial class DuckDbStore
{
    private const string LogsSchema = """

        CREATE TABLE IF NOT EXISTS win_events (
            agent_id VARCHAR NOT NULL, ts_utc TIMESTAMP NOT NULL, channel VARCHAR NOT NULL, record_id BIGINT NOT NULL, provider VARCHAR NOT NULL,
            event_id INTEGER NOT NULL, level VARCHAR NOT NULL, category VARCHAR NOT NULL, subject VARCHAR, message VARCHAR);
        CREATE TABLE IF NOT EXISTS applog_entries (
            agent_id VARCHAR NOT NULL, source VARCHAR NOT NULL, ts_utc TIMESTAMP NOT NULL, level VARCHAR NOT NULL, event VARCHAR, entity VARCHAR,
            duration_ms DOUBLE, size_bytes BIGINT, bytes_per_s DOUBLE, attributes VARCHAR, file VARCHAR NOT NULL, lines INTEGER NOT NULL,
            message VARCHAR NOT NULL);
        CREATE TABLE IF NOT EXISTS applog_minutes (
            agent_id VARCHAR NOT NULL, source VARCHAR NOT NULL, minute_utc TIMESTAMP NOT NULL, total INTEGER NOT NULL, warnings INTEGER NOT NULL,
            errors INTEGER NOT NULL, dropped INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS task_runs (
            agent_id VARCHAR NOT NULL, path VARCHAR NOT NULL, start_utc TIMESTAMP NOT NULL, end_utc TIMESTAMP, result INTEGER, result_text VARCHAR);
        CREATE TABLE IF NOT EXISTS snapshots (agent_id VARCHAR NOT NULL, kind VARCHAR NOT NULL, ts_utc TIMESTAMP NOT NULL, payload VARCHAR NOT NULL);
        """;

    /// <summary>
    /// Windows events, task runs, log counts and entries tagged by an event rule (job history) follow the metrics
    /// retention; other log entries (warnings, errors, stack traces) follow the raw-sample retention.
    /// </summary>
    private static async Task<(long Metrics, long Raw, long Snapshots)> ApplyLogsRetentionAsync(DuckDBConnection conn, DateTime metricsCutoff,
        DateTime rawCutoff, CancellationToken cancellationToken)
    {
        long metrics = await ExecAsync(conn, "DELETE FROM win_events WHERE ts_utc < $c;", cancellationToken, ("c", metricsCutoff)).ConfigureAwait(false);
        metrics += await ExecAsync(conn, "DELETE FROM applog_minutes WHERE minute_utc < $c;", cancellationToken, ("c", metricsCutoff)).ConfigureAwait(false);
        metrics += await ExecAsync(conn, "DELETE FROM task_runs WHERE start_utc < $c;", cancellationToken, ("c", metricsCutoff)).ConfigureAwait(false);
        metrics += await ExecAsync(conn, "DELETE FROM applog_entries WHERE event IS NOT NULL AND ts_utc < $c;", cancellationToken, ("c", metricsCutoff))
            .ConfigureAwait(false);
        long raw = await ExecAsync(conn, "DELETE FROM applog_entries WHERE event IS NULL AND ts_utc < $c;", cancellationToken, ("c", rawCutoff))
            .ConfigureAwait(false);
        long snapshots = await ExecAsync(conn, "DELETE FROM snapshots WHERE ts_utc < $c;", cancellationToken, ("c", metricsCutoff)).ConfigureAwait(false);
        return (metrics, raw, snapshots);
    }

    /// <summary>The latest snapshot of a kind (applog.sources, tasks.scheduled), or null.</summary>
    public async Task<T?> GetLatestSnapshotAsync<T>(string agentId, string kind, JsonTypeInfo<T> type, CancellationToken cancellationToken)
        where T : class
    {
        await using var conn = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = Command(conn, "SELECT payload FROM snapshots WHERE agent_id = $id AND kind = $kind ORDER BY ts_utc DESC LIMIT 1;",
            ("id", agentId), ("kind", kind));
        return Parse(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string, type);
    }

    /// <summary>
    /// Windows events in the window, newest first. Duplicates from a re-read (same channel and record id) are shown once.
    /// </summary>
    public async Task<IReadOnlyList<WindowsEvent>> GetWindowsEventsAsync(string agentId, TimeRange range, string? category, bool errorsOnly, int limit,
        CancellationToken cancellationToken)
    {
        var filter = (category is null ? string.Empty : " AND category = $cat")
            + (errorsOnly ? " AND level IN ('Critical', 'Error')" : string.Empty);
        var parameters = new List<(string, object?)> { ("id", agentId), ("from", range.FromUtc), ("to", range.ToUtc), ("n", (long)limit) };
        if (category is not null)
        {
            parameters.Add(("cat", category));
        }

        await using var conn = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = Command(conn, $"""
            SELECT ts_utc, channel, record_id, provider, event_id, level, category, subject, message FROM win_events
            WHERE agent_id = $id AND ts_utc >= $from AND ts_utc < $to {filter}
            QUALIFY ROW_NUMBER() OVER (PARTITION BY channel, record_id, ts_utc) = 1
            ORDER BY ts_utc DESC, record_id DESC LIMIT $n;
            """, [.. parameters]);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var list = new List<WindowsEvent>();
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new WindowsEvent(Utc(r.GetDateTime(0)), r.GetString(1), r.GetInt64(2), r.GetString(3), r.GetInt32(4), r.GetString(5), r.GetString(6),
                NullableString(r, 7), NullableString(r, 8)));
        }

        return list;
    }

    /// <summary>Event counts per category and level in the window, most severe and most frequent first.</summary>
    public async Task<IReadOnlyList<WindowsEventCount>> GetWindowsEventCountsAsync(string agentId, TimeRange range, CancellationToken cancellationToken)
    {
        await using var conn = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = Command(conn, """
            SELECT category, level, COUNT(DISTINCT (channel, record_id, ts_utc)) AS n, MAX(ts_utc) FROM win_events
            WHERE agent_id = $id AND ts_utc >= $from AND ts_utc < $to
            GROUP BY category, level
            ORDER BY CASE level WHEN 'Critical' THEN 0 WHEN 'Error' THEN 1 WHEN 'Warning' THEN 2 ELSE 3 END, n DESC;
            """, ("id", agentId), ("from", range.FromUtc), ("to", range.ToUtc));
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var list = new List<WindowsEventCount>();
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new WindowsEventCount(r.GetString(0), r.GetString(1), r.GetInt64(2), Utc(r.GetDateTime(3))));
        }

        return list;
    }

    /// <summary>Critical and error Windows events per minute (for the timeline).</summary>
    public Task<IReadOnlyList<(DateTime TimeUtc, long Count)>> GetWindowsErrorCountsAsync(string agentId, TimeRange range, CancellationToken cancellationToken) =>
        CountsAsync("""
            SELECT date_trunc('minute', ts_utc) AS m, COUNT(DISTINCT (channel, record_id)) FROM win_events
            WHERE agent_id = $id AND ts_utc >= $from AND ts_utc < $to AND level IN ('Critical', 'Error')
            GROUP BY m ORDER BY m;
            """, agentId, range, cancellationToken);

    /// <summary>Custom log errors (Error and Critical) per minute, all sources (for the timeline).</summary>
    public Task<IReadOnlyList<(DateTime TimeUtc, long Count)>> GetAppLogErrorCountsAsync(string agentId, TimeRange range, CancellationToken cancellationToken) =>
        CountsAsync("""
            SELECT minute_utc, SUM(errors)::BIGINT FROM applog_minutes
            WHERE agent_id = $id AND minute_utc >= $from AND minute_utc < $to
            GROUP BY minute_utc ORDER BY minute_utc;
            """, agentId, range, cancellationToken);

    /// <summary>Entry counts per custom log source in the window (partial minute rows are summed).</summary>
    public async Task<IReadOnlyList<AppLogTotals>> GetAppLogTotalsAsync(string agentId, TimeRange range, CancellationToken cancellationToken)
    {
        await using var conn = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = Command(conn, """
            SELECT source, SUM(total)::BIGINT, SUM(warnings)::BIGINT, SUM(errors)::BIGINT, SUM(dropped)::BIGINT FROM applog_minutes
            WHERE agent_id = $id AND minute_utc >= $from AND minute_utc < $to
            GROUP BY source ORDER BY source;
            """, ("id", agentId), ("from", range.FromUtc), ("to", range.ToUtc));
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var list = new List<AppLogTotals>();
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new AppLogTotals(r.GetString(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4)));
        }

        return list;
    }

    /// <summary>Custom log entries in the window, newest first: only those tagged by an event rule, or all notable ones.</summary>
    public async Task<IReadOnlyList<AppLogEntry>> GetAppLogEntriesAsync(string agentId, TimeRange range, string? source, bool eventsOnly, int limit,
        CancellationToken cancellationToken)
    {
        var filter = (source is null ? string.Empty : " AND source = $src") + (eventsOnly ? " AND event IS NOT NULL" : " AND event IS NULL");
        var parameters = new List<(string, object?)> { ("id", agentId), ("from", range.FromUtc), ("to", range.ToUtc), ("n", (long)limit) };
        if (source is not null)
        {
            parameters.Add(("src", source));
        }

        await using var conn = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = Command(conn, $"""
            SELECT source, ts_utc, level, message, event, entity, duration_ms, size_bytes, bytes_per_s, attributes, file, lines FROM applog_entries
            WHERE agent_id = $id AND ts_utc >= $from AND ts_utc < $to {filter}
            ORDER BY ts_utc DESC LIMIT $n;
            """, [.. parameters]);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var list = new List<AppLogEntry>();
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new AppLogEntry(r.GetString(0), Utc(r.GetDateTime(1)), r.GetString(2), r.GetString(3), NullableString(r, 4), NullableString(r, 5),
                NullableDouble(r, 6), NullableLong(r, 7), NullableDouble(r, 8),
                Parse(NullableString(r, 9), ContractsJsonContext.Default.IReadOnlyDictionaryStringString), r.GetString(10), r.GetInt32(11)));
        }

        return list;
    }

    /// <summary>Job start/end/failed entries of custom logs (events named <c>job:phase</c>) in the window, oldest first.</summary>
    public async Task<IReadOnlyList<AppLogEntry>> GetAppLogJobEntriesAsync(string agentId, TimeRange range, string? source, int limit,
        CancellationToken cancellationToken)
    {
        var parameters = new List<(string, object?)> { ("id", agentId), ("from", range.FromUtc), ("to", range.ToUtc), ("n", (long)limit) };
        if (source is not null)
        {
            parameters.Add(("src", source));
        }

        await using var conn = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = Command(conn, $"""
            SELECT * FROM (
                SELECT source, ts_utc, level, message, event, entity, duration_ms, size_bytes, bytes_per_s, attributes, file, lines FROM applog_entries
                WHERE agent_id = $id AND ts_utc >= $from AND ts_utc < $to {(source is null ? string.Empty : "AND source = $src")}
                  AND (event LIKE '%:start' OR event LIKE '%:end' OR event LIKE '%:failed')
                ORDER BY ts_utc DESC LIMIT $n)
            ORDER BY ts_utc;
            """, [.. parameters]);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var list = new List<AppLogEntry>();
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new AppLogEntry(r.GetString(0), Utc(r.GetDateTime(1)), r.GetString(2), r.GetString(3), NullableString(r, 4), NullableString(r, 5),
                NullableDouble(r, 6), NullableLong(r, 7), NullableDouble(r, 8),
                Parse(NullableString(r, 9), ContractsJsonContext.Default.IReadOnlyDictionaryStringString), r.GetString(10), r.GetInt32(11)));
        }

        return list;
    }

    /// <summary>Scheduled task runs that started in the window, newest first.</summary>
    public async Task<IReadOnlyList<TaskRunRow>> GetTaskRunsAsync(string agentId, TimeRange range, int limit, CancellationToken cancellationToken)
    {
        await using var conn = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = Command(conn, """
            SELECT path, start_utc, end_utc, result, result_text FROM task_runs
            WHERE agent_id = $id AND start_utc >= $from AND start_utc < $to
            ORDER BY start_utc DESC LIMIT $n;
            """, ("id", agentId), ("from", range.FromUtc), ("to", range.ToUtc), ("n", (long)limit));
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var list = new List<TaskRunRow>();
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new TaskRunRow(r.GetString(0), Utc(r.GetDateTime(1)), NullableUtc(r, 2), NullableInt(r, 3), NullableString(r, 4)));
        }

        return list;
    }

    private async Task<IReadOnlyList<(DateTime TimeUtc, long Count)>> CountsAsync(string sql, string agentId, TimeRange range, CancellationToken cancellationToken)
    {
        await using var conn = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = Command(conn, sql, ("id", agentId), ("from", range.FromUtc), ("to", range.ToUtc));
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var list = new List<(DateTime, long)>();
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add((Utc(r.GetDateTime(0)), r.GetInt64(1)));
        }

        return list;
    }
}
