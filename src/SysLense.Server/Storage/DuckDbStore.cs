using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using DuckDB.NET.Data;
using SysLense.Contracts;
using SysLense.Contracts.Api;
using SysLense.Contracts.Payloads;
using SysLense.Core.Timeline;

namespace SysLense.Server.Storage;

/// <summary>
/// The analysis store (SPEC §6): one DuckDB file per installation. A root connection keeps the database open and
/// every operation uses a duplicate of it. Writes are serialized; each ingested page is one transaction that also
/// advances the agent's cursor, so pulls are exactly-once and resumable.
/// </summary>
internal sealed partial class DuckDbStore : IAsyncDisposable, IDisposable
{
    private const int SchemaVersion = 1;

    private static readonly HashSet<string> s_tables = new(StringComparer.Ordinal)
    {
        "agent_state", "metrics", "process_samples", "agent_footprint", "disk_space", "host_snapshots", "raw_batches", "ingest_events",
        "iis_requests", "iis_clients", "iis_samples", "iis_sites",
        "sql_waits", "sql_requests", "sql_queries", "sql_job_runs", "sql_backups", "sql_errorlog", "sql_snapshots", "sql_commandlog",
        "win_events", "applog_entries", "applog_minutes", "task_runs", "snapshots", "health_reports", "server_notes",
    };

    private readonly string _path;
    private readonly int _memoryLimitMb;
    private readonly int _threads;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private DuckDBConnection? _root;

    public DuckDbStore(string path, int memoryLimitMb = 1024, int threads = 0)
    {
        _path = path;
        _memoryLimitMb = memoryLimitMb;
        _threads = threads;
    }

    public string DatabasePath => _path;

    // ---------------------------------------------------------------- agent state

    public async Task<AgentStateRow?> GetAgentStateAsync(string agentId, CancellationToken cancellationToken)
    {
        var rows = await QueryAgentStatesAsync(agentId, cancellationToken).ConfigureAwait(false);
        return rows.Count > 0 ? rows[0] : null;
    }

    public Task<IReadOnlyList<AgentStateRow>> GetAgentStatesAsync(CancellationToken cancellationToken) =>
        QueryAgentStatesAsync(null, cancellationToken);

    public Task RecordAttemptAsync(string agentId, DateTime nowUtc, string? error, CancellationToken cancellationToken) =>
        WriteAsync(async conn =>
        {
            await EnsureAgentRowAsync(conn, agentId, cancellationToken).ConfigureAwait(false);
            var sql = error is null
                ? "UPDATE agent_state SET last_attempt_utc = $now, last_success_utc = $now, last_error = NULL, consecutive_failures = 0 WHERE agent_id = $id;"
                : "UPDATE agent_state SET last_attempt_utc = $now, last_error = $err, consecutive_failures = consecutive_failures + 1 WHERE agent_id = $id;";
            var parameters = error is null
                ? new (string, object?)[] { ("id", agentId), ("now", nowUtc) }
                : [("id", agentId), ("now", nowUtc), ("err", error)];
            await ExecAsync(conn, sql, cancellationToken, parameters).ConfigureAwait(false);
        }, cancellationToken);

    public Task UpdateHealthAsync(string agentId, AgentHealth health, DateTime nowUtc, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(health);
        return WriteAsync(async conn =>
        {
            await EnsureAgentRowAsync(conn, agentId, cancellationToken).ConfigureAwait(false);
            await ExecAsync(conn, """
                UPDATE agent_state SET machine_name = $machine, time_zone_id = $tz, agent_version = $ver,
                    clock_skew_s = $skew, health_json = $json, health_utc = $now
                WHERE agent_id = $id;
                """, cancellationToken,
                ("id", agentId), ("machine", health.MachineName), ("tz", health.TimeZoneId), ("ver", health.AgentVersion),
                ("skew", (health.NowUtc - nowUtc).TotalSeconds),
                ("json", JsonSerializer.Serialize(health, ContractsJsonContext.Default.AgentHealth)), ("now", nowUtc)).ConfigureAwait(false);
        }, cancellationToken);
    }

    public Task ResetCursorAsync(string agentId, IngestEvent reason, CancellationToken cancellationToken) =>
        WriteAsync(async conn =>
        {
            await EnsureAgentRowAsync(conn, agentId, cancellationToken).ConfigureAwait(false);
            await ExecAsync(conn, "UPDATE agent_state SET cursor = 0 WHERE agent_id = $id;", cancellationToken, ("id", agentId))
                .ConfigureAwait(false);
            await InsertEventAsync(conn, reason, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    public Task AddEventAsync(IngestEvent e, CancellationToken cancellationToken) =>
        WriteAsync(conn => InsertEventAsync(conn, e, cancellationToken), cancellationToken);

    // ---------------------------------------------------------------- ingest

    /// <summary>
    /// Ingests one page in a single transaction: rows for every batch whose cursor is above the stored cursor,
    /// then the new cursor. Unknown kinds are kept raw; unreadable payloads are kept raw and reported as events.
    /// </summary>
    public async Task<IngestResult> IngestPageAsync(string agentId, BatchPage page, DateTime nowUtc, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(page);
        IngestResult? result = null;
        await WriteAsync(async conn =>
        {
            await EnsureAgentRowAsync(conn, agentId, cancellationToken).ConfigureAwait(false);
            await using var tx = await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var cursor = await ScalarLongAsync(conn, "SELECT cursor FROM agent_state WHERE agent_id = $id;", cancellationToken, ("id", agentId))
                .ConfigureAwait(false);

            var rows = new IngestRows(agentId);
            int ingested = 0, skipped = 0, unknown = 0, invalid = 0;
            var newCursor = cursor;
            foreach (var item in page.Items)
            {
                if (item.Cursor <= cursor)
                {
                    skipped++;
                    continue;
                }

                newCursor = Math.Max(newCursor, item.Cursor);
                switch (rows.TryAdd(item))
                {
                    case AddOutcome.Added:
                        ingested++;
                        break;
                    case AddOutcome.Unknown:
                        unknown++;
                        break;
                    default:
                        invalid++;
                        rows.Events.Add(new IngestEvent(agentId, nowUtc, IngestEventKinds.InvalidPayload,
                            string.Create(CultureInfo.InvariantCulture, $"Batch {item.Cursor} ({item.Kind}) could not be read; stored raw.")));
                        break;
                }
            }

            rows.AppendAll(conn);
            foreach (var e in rows.Events)
            {
                await InsertEventAsync(conn, e, cancellationToken).ConfigureAwait(false);
            }

            await ExecAsync(conn, "UPDATE agent_state SET cursor = $c, batches_ingested = batches_ingested + $n WHERE agent_id = $id;",
                cancellationToken, ("id", agentId), ("c", newCursor), ("n", (long)(ingested + unknown + invalid))).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            result = new IngestResult(ingested, skipped, unknown, invalid, newCursor);
        }, cancellationToken).ConfigureAwait(false);
        return result!;
    }

    // ---------------------------------------------------------------- queries

    /// <summary>
    /// A metric bucketed over <paramref name="range"/>. Per minute, rows of the same instance are merged
    /// (sample-weighted average, e.g. a partial minute flushed at agent shutdown plus the rest after restart). If
    /// <paramref name="instance"/> is null, instances are summed per minute (e.g. all network adapters). Each bucket
    /// is then the average of its per-minute averages, the minimum of minima and the maximum of maxima.
    /// </summary>
    public async Task<IReadOnlyList<SeriesPoint>> GetSeriesAsync(string agentId, string metric, string? instance, TimeRange range,
        TimeSpan bucket, CancellationToken cancellationToken)
    {
        await using var conn = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var instanceFilter = instance is null ? string.Empty : "AND instance = $inst";
        var parameters = new List<(string, object?)>
        {
            ("id", agentId), ("metric", metric), ("from", range.FromUtc), ("to", range.ToUtc), ("bucket", (long)bucket.TotalSeconds),
        };
        if (instance is not null)
        {
            parameters.Add(("inst", instance));
        }

        await using var cmd = Command(conn, $"""
            WITH per_inst AS (
                SELECT minute_utc, instance,
                       SUM(avg * samples) / SUM(samples) AS a, MIN(min) AS mn, MAX(max) AS mx
                FROM metrics
                WHERE agent_id = $id AND metric = $metric {instanceFilter}
                  AND minute_utc >= $from AND minute_utc < $to AND samples > 0
                GROUP BY minute_utc, instance),
            per_min AS (
                SELECT minute_utc, SUM(a) AS a, SUM(mn) AS mn, SUM(mx) AS mx FROM per_inst GROUP BY minute_utc)
            SELECT time_bucket(to_seconds($bucket), minute_utc, TIMESTAMP '2000-01-03 00:00:00') AS t,
                   AVG(a), MIN(mn), MAX(mx)
            FROM per_min GROUP BY t ORDER BY t;
            """, [.. parameters]);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var points = new List<SeriesPoint>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            points.Add(new SeriesPoint(Utc(reader.GetDateTime(0)), reader.GetDouble(1), reader.GetDouble(2), reader.GetDouble(3)));
        }

        return points;
    }

    public async Task<HostSnapshotPayload?> GetLatestHostSnapshotAsync(string agentId, CancellationToken cancellationToken)
    {
        await using var conn = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = Command(conn, """
            SELECT ts_utc, machine_name, os_product_name, os_version, os_build, os_ubr, os_display_version, cpu_model,
                   logical_processors, total_physical_memory_bytes, last_boot_utc, uptime_seconds, time_zone_id,
                   tz_offset_minutes, agent_version
            FROM host_snapshots WHERE agent_id = $id ORDER BY ts_utc DESC LIMIT 1;
            """, ("id", agentId));
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return ReadHostSnapshot(r);
    }

    public async Task<IReadOnlyList<VolumeSpace>> GetLatestDiskSpaceAsync(string agentId, CancellationToken cancellationToken)
    {
        await using var conn = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = Command(conn, """
            SELECT volume, label, file_system, total_bytes, free_bytes FROM disk_space
            WHERE agent_id = $id AND ts_utc = (SELECT MAX(ts_utc) FROM disk_space WHERE agent_id = $id)
            ORDER BY volume;
            """, ("id", agentId));
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var list = new List<VolumeSpace>();
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new VolumeSpace(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetInt64(4)));
        }

        return list;
    }

    /// <summary>Earliest and latest metric minute stored for an agent.</summary>
    public async Task<(DateTime From, DateTime To)?> GetMetricExtentAsync(string agentId, CancellationToken cancellationToken)
    {
        await using var conn = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = Command(conn, "SELECT MIN(minute_utc), MAX(minute_utc) FROM metrics WHERE agent_id = $id;", ("id", agentId));
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await r.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadExtent(r) : null;
    }

    public async Task<IReadOnlyList<IngestEvent>> GetRecentEventsAsync(string? agentId, int limit, CancellationToken cancellationToken)
    {
        await using var conn = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var filter = agentId is null ? string.Empty : "WHERE agent_id = $id";
        var parameters = agentId is null
            ? new (string, object?)[] { ("n", (long)limit) }
            : [("id", agentId), ("n", (long)limit)];
        await using var cmd = Command(conn, $"SELECT agent_id, ts_utc, kind, detail FROM ingest_events {filter} ORDER BY ts_utc DESC LIMIT $n;",
            parameters);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var list = new List<IngestEvent>();
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new IngestEvent(r.GetString(0), Utc(r.GetDateTime(1)), r.GetString(2), r.GetString(3)));
        }

        return list;
    }

    /// <summary>Row count of a table, optionally for one agent (diagnostics and tests).</summary>
    internal async Task<long> CountAsync(string table, string? agentId, CancellationToken cancellationToken)
    {
        if (!s_tables.Contains(table))
        {
            throw new ArgumentException($"Unknown table {table}.", nameof(table));
        }

        await using var conn = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return agentId is null
            ? await ScalarLongAsync(conn, $"SELECT COUNT(*) FROM {table};", cancellationToken).ConfigureAwait(false)
            : await ScalarLongAsync(conn, $"SELECT COUNT(*) FROM {table} WHERE agent_id = $id;", cancellationToken, ("id", agentId))
                .ConfigureAwait(false);
    }

    // ---------------------------------------------------------------- retention

    public async Task<RetentionResult> ApplyRetentionAsync(DateTime nowUtc, int metricsDays, int rawSamplesDays, int unknownDays,
        int queryStatsDays, CancellationToken cancellationToken)
    {
        RetentionResult? result = null;
        await WriteAsync(async conn =>
        {
            var metricsCutoff = nowUtc.AddDays(-metricsDays);
            var rawCutoff = nowUtc.AddDays(-rawSamplesDays);
            var unknownCutoff = nowUtc.AddDays(-unknownDays);

            long metrics = await ExecAsync(conn, "DELETE FROM metrics WHERE minute_utc < $c;", cancellationToken, ("c", metricsCutoff)).ConfigureAwait(false);
            metrics += await ExecAsync(conn, "DELETE FROM iis_requests WHERE minute_utc < $c;", cancellationToken, ("c", metricsCutoff)).ConfigureAwait(false);
            long raw = await ExecAsync(conn, "DELETE FROM process_samples WHERE ts_utc < $c;", cancellationToken, ("c", rawCutoff)).ConfigureAwait(false);
            raw += await ExecAsync(conn, "DELETE FROM agent_footprint WHERE ts_utc < $c;", cancellationToken, ("c", rawCutoff)).ConfigureAwait(false);
            raw += await ExecAsync(conn, "DELETE FROM iis_samples WHERE ts_utc < $c;", cancellationToken, ("c", rawCutoff)).ConfigureAwait(false);
            raw += await ExecAsync(conn, "DELETE FROM iis_clients WHERE minute_utc < $c;", cancellationToken, ("c", rawCutoff)).ConfigureAwait(false);
            long snapshots = await ExecAsync(conn, "DELETE FROM disk_space WHERE ts_utc < $c;", cancellationToken, ("c", metricsCutoff)).ConfigureAwait(false);
            snapshots += await ExecAsync(conn, "DELETE FROM host_snapshots WHERE ts_utc < $c;", cancellationToken, ("c", metricsCutoff)).ConfigureAwait(false);
            snapshots += await ExecAsync(conn, "DELETE FROM iis_sites WHERE ts_utc < $c;", cancellationToken, ("c", metricsCutoff)).ConfigureAwait(false);
            var (sqlMetrics, sqlRaw, sqlSnapshots) = await ApplySqlRetentionAsync(conn, metricsCutoff, rawCutoff, nowUtc.AddDays(-queryStatsDays),
                cancellationToken).ConfigureAwait(false);
            metrics += sqlMetrics;
            var (logMetrics, logRaw, logSnapshots) = await ApplyLogsRetentionAsync(conn, metricsCutoff, rawCutoff, cancellationToken).ConfigureAwait(false);
            metrics += logMetrics;
            raw += logRaw;
            snapshots += logSnapshots;
            raw += sqlRaw;
            snapshots += sqlSnapshots;
            long unknown = await ExecAsync(conn, "DELETE FROM raw_batches WHERE created_utc < $c;", cancellationToken, ("c", unknownCutoff)).ConfigureAwait(false);
            long events = await ExecAsync(conn, "DELETE FROM ingest_events WHERE ts_utc < $c;", cancellationToken, ("c", metricsCutoff)).ConfigureAwait(false);
            await ExecAsync(conn, "CHECKPOINT;", cancellationToken).ConfigureAwait(false);
            result = new RetentionResult(metrics, raw, snapshots, unknown, events);
        }, cancellationToken).ConfigureAwait(false);
        return result!;
    }

    /// <summary>Space used by data in the database file (used blocks × block size). Freed blocks are reused, so this bounds the file's growth.</summary>
    public async Task<long> GetUsedBytesAsync(CancellationToken cancellationToken)
    {
        long used = 0;
        await WriteAsync(async conn =>
        {
            // Recent writes sit in the WAL until a checkpoint moves them into blocks; only then are the blocks counted.
            await ExecAsync(conn, "CHECKPOINT;", cancellationToken).ConfigureAwait(false);
            await using var cmd = Command(conn, "SELECT CAST(block_size * used_blocks AS BIGINT) FROM pragma_database_size() WHERE database_name = current_database();");
            used = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is long bytes ? bytes : 0;
        }, cancellationToken).ConfigureAwait(false);
        return used;
    }

    /// <summary>
    /// Size cap (SPEC §4): while the data uses more than <paramref name="maxBytes"/>, deletes the oldest whole day of every
    /// kind of data. The most recent <paramref name="keepDays"/> day(s) are never deleted, so a cap that is too small cannot
    /// empty the store; <see cref="SizeCapResult.StillOver"/> then says so.
    /// </summary>
    public async Task<SizeCapResult> EnforceSizeCapAsync(DateTime nowUtc, long maxBytes, int keepDays, CancellationToken cancellationToken)
    {
        var used = await GetUsedBytesAsync(cancellationToken).ConfigureAwait(false);
        var daysRemoved = 0;
        while (used > maxBytes)
        {
            var oldest = await GetOldestDataUtcAsync(cancellationToken).ConfigureAwait(false);
            var cutoff = oldest?.Date.AddDays(1);
            if (cutoff is null || cutoff > nowUtc.Date.AddDays(-keepDays + 1))
            {
                return new SizeCapResult(daysRemoved, used, StillOver: true);
            }

            // Everything older than the cut-off: the same deletes as age-based retention, with "now" moved back.
            await ApplyRetentionAsync(cutoff.Value, 0, 0, 0, 0, cancellationToken).ConfigureAwait(false);
            daysRemoved++;
            used = await GetUsedBytesAsync(cancellationToken).ConfigureAwait(false);
        }

        return new SizeCapResult(daysRemoved, used, StillOver: false);
    }

    /// <summary>The oldest timestamp of the high-volume data (metrics, IIS, SQL requests, logs, events), or null if there is none.</summary>
    internal async Task<DateTime?> GetOldestDataUtcAsync(CancellationToken cancellationToken)
    {
        await using var conn = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = Command(conn, """
            SELECT MIN(t) FROM (
                SELECT MIN(minute_utc) AS t FROM metrics
                UNION ALL SELECT MIN(minute_utc) FROM iis_requests
                UNION ALL SELECT MIN(minute_utc) FROM iis_clients
                UNION ALL SELECT MIN(ts_utc) FROM iis_samples
                UNION ALL SELECT MIN(ts_utc) FROM process_samples
                UNION ALL SELECT MIN(ts_utc) FROM sql_requests
                UNION ALL SELECT MIN(from_utc) FROM sql_queries
                UNION ALL SELECT MIN(ts_utc) FROM win_events
                UNION ALL SELECT MIN(ts_utc) FROM applog_entries
                UNION ALL SELECT MIN(created_utc) FROM raw_batches);
            """);
        return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is DateTime t ? DateTime.SpecifyKind(t, DateTimeKind.Utc) : null;
    }

    // ---------------------------------------------------------------- lifecycle

    public void Dispose()
    {
        _root?.Dispose();
        _root = null;
        _writeLock.Dispose();
        _initLock.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task<DuckDBConnection> OpenAsync(CancellationToken cancellationToken)
    {
        // The open root connection keeps the database instance alive; DuckDB.NET shares that instance with every
        // connection to the same file in this process (Duplicate() only works for in-memory databases).
        var root = _root ?? await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var conn = new DuckDBConnection(root.ConnectionString);
        try
        {
            await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
            return conn;
        }
        catch
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task<DuckDBConnection> InitializeAsync(CancellationToken cancellationToken)
    {
        await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_root is not null)
            {
                return _root;
            }

            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var root = new DuckDBConnection($"Data Source={_path}");
            try
            {
                await root.OpenAsync(cancellationToken).ConfigureAwait(false);
                await ExecAsync(root, string.Create(CultureInfo.InvariantCulture, $"SET memory_limit = '{_memoryLimitMb}MB';"), cancellationToken)
                    .ConfigureAwait(false);
                if (_threads > 0)
                {
                    await ExecAsync(root, string.Create(CultureInfo.InvariantCulture, $"SET threads = {_threads};"), cancellationToken)
                        .ConfigureAwait(false);
                }

                await ExecAsync(root, Schema, cancellationToken).ConfigureAwait(false);
                await ExecAsync(root, "INSERT OR IGNORE INTO schema_info VALUES ('version', $v);", cancellationToken,
                    ("v", SchemaVersion.ToString(CultureInfo.InvariantCulture))).ConfigureAwait(false);
            }
            catch
            {
                await root.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            _root = root;
            return root;
        }
        finally
        {
            _initLock.Release();
        }
    }

    private async Task WriteAsync(Func<DuckDBConnection, Task> action, CancellationToken cancellationToken)
    {
        await using var conn = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await action(conn).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task<IReadOnlyList<AgentStateRow>> QueryAgentStatesAsync(string? agentId, CancellationToken cancellationToken)
    {
        await using var conn = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var filter = agentId is null ? string.Empty : "WHERE agent_id = $id";
        var parameters = agentId is null ? Array.Empty<(string, object?)>() : [("id", agentId)];
        await using var cmd = Command(conn, $"""
            SELECT agent_id, cursor, last_attempt_utc, last_success_utc, last_error, consecutive_failures, machine_name,
                   time_zone_id, agent_version, clock_skew_s, health_json, health_utc, batches_ingested
            FROM agent_state {filter} ORDER BY agent_id;
            """, parameters);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var list = new List<AgentStateRow>();
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(ReadAgentState(r));
        }

        return list;
    }

    private static Task<int> EnsureAgentRowAsync(DuckDBConnection conn, string agentId, CancellationToken cancellationToken) =>
        ExecAsync(conn, "INSERT OR IGNORE INTO agent_state (agent_id) VALUES ($id);", cancellationToken, ("id", agentId));

    private static Task<int> InsertEventAsync(DuckDBConnection conn, IngestEvent e, CancellationToken cancellationToken) =>
        ExecAsync(conn, "INSERT INTO ingest_events VALUES ($id, $ts, $kind, $detail);", cancellationToken,
            ("id", e.AgentId), ("ts", e.TimestampUtc), ("kind", e.Kind), ("detail", e.Detail));

    private static DuckDBCommand Command(DuckDBConnection conn, string sql, params (string Name, object? Value)[] parameters)
    {
        var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.Add(new DuckDBParameter(name, value ?? DBNull.Value));
        }

        return cmd;
    }

    private static async Task<int> ExecAsync(DuckDBConnection conn, string sql, CancellationToken cancellationToken,
        params (string Name, object? Value)[] parameters)
    {
        await using var cmd = Command(conn, sql, parameters);
        return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<long> ScalarLongAsync(DuckDBConnection conn, string sql, CancellationToken cancellationToken,
        params (string Name, object? Value)[] parameters)
    {
        await using var cmd = Command(conn, sql, parameters);
        var value = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is null or DBNull ? 0 : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    private static AgentStateRow ReadAgentState(DbDataReader r) =>
        new(r.GetString(0), r.GetInt64(1), NullableUtc(r, 2), NullableUtc(r, 3),
            r.IsDBNull(4) ? null : r.GetString(4), r.GetInt32(5), r.IsDBNull(6) ? null : r.GetString(6),
            r.IsDBNull(7) ? null : r.GetString(7), r.IsDBNull(8) ? null : r.GetString(8),
            r.IsDBNull(9) ? null : r.GetDouble(9), r.IsDBNull(10) ? null : r.GetString(10), NullableUtc(r, 11), r.GetInt64(12));

    private static HostSnapshotPayload ReadHostSnapshot(DbDataReader r) =>
        new(Utc(r.GetDateTime(0)), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt32(4),
            r.IsDBNull(5) ? null : r.GetInt32(5), r.IsDBNull(6) ? null : r.GetString(6), r.GetString(7), r.GetInt32(8),
            r.GetInt64(9), Utc(r.GetDateTime(10)), r.GetInt64(11), r.GetString(12), r.GetInt32(13), r.GetString(14));

    private static (DateTime From, DateTime To)? ReadExtent(DbDataReader r) =>
        r.IsDBNull(0) ? null : (Utc(r.GetDateTime(0)), Utc(r.GetDateTime(1)));

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private static DateTime? NullableUtc(DbDataReader r, int ordinal) => r.IsDBNull(ordinal) ? null : Utc(r.GetDateTime(ordinal));

    private const string Schema = """
        CREATE TABLE IF NOT EXISTS schema_info (key VARCHAR PRIMARY KEY, value VARCHAR NOT NULL);
        CREATE TABLE IF NOT EXISTS agent_state (
            agent_id VARCHAR PRIMARY KEY,
            cursor BIGINT NOT NULL DEFAULT 0,
            last_attempt_utc TIMESTAMP,
            last_success_utc TIMESTAMP,
            last_error VARCHAR,
            consecutive_failures INTEGER NOT NULL DEFAULT 0,
            machine_name VARCHAR,
            time_zone_id VARCHAR,
            agent_version VARCHAR,
            clock_skew_s DOUBLE,
            health_json VARCHAR,
            health_utc TIMESTAMP,
            batches_ingested BIGINT NOT NULL DEFAULT 0);
        CREATE TABLE IF NOT EXISTS metrics (
            agent_id VARCHAR NOT NULL, metric VARCHAR NOT NULL, instance VARCHAR NOT NULL, minute_utc TIMESTAMP NOT NULL,
            avg DOUBLE NOT NULL, min DOUBLE NOT NULL, max DOUBLE NOT NULL, samples INTEGER NOT NULL, sum DOUBLE);
        CREATE TABLE IF NOT EXISTS process_samples (
            agent_id VARCHAR NOT NULL, ts_utc TIMESTAMP NOT NULL, list VARCHAR NOT NULL, rank INTEGER NOT NULL,
            pid INTEGER NOT NULL, name VARCHAR NOT NULL, app_pool VARCHAR, cpu_pct DOUBLE,
            private_bytes BIGINT NOT NULL, working_set_bytes BIGINT NOT NULL);
        CREATE TABLE IF NOT EXISTS agent_footprint (
            agent_id VARCHAR NOT NULL, ts_utc TIMESTAMP NOT NULL, cpu_pct DOUBLE, private_bytes BIGINT NOT NULL,
            working_set_bytes BIGINT NOT NULL);
        CREATE TABLE IF NOT EXISTS disk_space (
            agent_id VARCHAR NOT NULL, ts_utc TIMESTAMP NOT NULL, volume VARCHAR NOT NULL, label VARCHAR NOT NULL,
            file_system VARCHAR NOT NULL, total_bytes BIGINT NOT NULL, free_bytes BIGINT NOT NULL);
        CREATE TABLE IF NOT EXISTS host_snapshots (
            agent_id VARCHAR NOT NULL, ts_utc TIMESTAMP NOT NULL, machine_name VARCHAR NOT NULL, os_product_name VARCHAR NOT NULL,
            os_version VARCHAR NOT NULL, os_build INTEGER NOT NULL, os_ubr INTEGER, os_display_version VARCHAR,
            cpu_model VARCHAR NOT NULL, logical_processors INTEGER NOT NULL, total_physical_memory_bytes BIGINT NOT NULL,
            last_boot_utc TIMESTAMP NOT NULL, uptime_seconds BIGINT NOT NULL, time_zone_id VARCHAR NOT NULL,
            tz_offset_minutes INTEGER NOT NULL, agent_version VARCHAR NOT NULL);
        CREATE TABLE IF NOT EXISTS raw_batches (
            agent_id VARCHAR NOT NULL, cursor BIGINT NOT NULL, kind VARCHAR NOT NULL, created_utc TIMESTAMP NOT NULL,
            payload VARCHAR NOT NULL);
        CREATE TABLE IF NOT EXISTS ingest_events (
            agent_id VARCHAR NOT NULL, ts_utc TIMESTAMP NOT NULL, kind VARCHAR NOT NULL, detail VARCHAR NOT NULL);
        CREATE TABLE IF NOT EXISTS iis_requests (
            agent_id VARCHAR NOT NULL, site_id INTEGER NOT NULL, method VARCHAR NOT NULL, url VARCHAR, minute_utc TIMESTAMP NOT NULL,
            count INTEGER NOT NULL, s2xx INTEGER NOT NULL, s3xx INTEGER NOT NULL, s4xx INTEGER NOT NULL, s5xx INTEGER NOT NULL,
            time_avg_ms DOUBLE, time_p95_ms DOUBLE, time_max_ms DOUBLE, time_sum_ms DOUBLE, bytes_sent BIGINT, bytes_received BIGINT);
        CREATE TABLE IF NOT EXISTS iis_clients (
            agent_id VARCHAR NOT NULL, site_id INTEGER NOT NULL, client VARCHAR NOT NULL, minute_utc TIMESTAMP NOT NULL,
            count INTEGER NOT NULL, s4xx INTEGER NOT NULL, s404 INTEGER NOT NULL, s5xx INTEGER NOT NULL, time_sum_ms DOUBLE,
            time_max_ms DOUBLE, bytes_sent BIGINT, distinct_urls INTEGER NOT NULL, top_urls VARCHAR NOT NULL, user_agent VARCHAR);
        CREATE TABLE IF NOT EXISTS iis_samples (
            agent_id VARCHAR NOT NULL, ts_utc TIMESTAMP NOT NULL, site_id INTEGER NOT NULL, method VARCHAR NOT NULL,
            uri_stem VARCHAR NOT NULL, uri_query VARCHAR, host VARCHAR, status INTEGER NOT NULL, substatus INTEGER NOT NULL,
            win32_status INTEGER NOT NULL, time_taken_ms INTEGER, bytes_sent BIGINT, bytes_received BIGINT, client VARCHAR,
            user_name VARCHAR, user_agent VARCHAR, reasons VARCHAR NOT NULL);
        CREATE TABLE IF NOT EXISTS iis_sites (agent_id VARCHAR NOT NULL, ts_utc TIMESTAMP NOT NULL, payload VARCHAR NOT NULL);
        """ + SqlSchema + LogsSchema + HealthSchema;
}
