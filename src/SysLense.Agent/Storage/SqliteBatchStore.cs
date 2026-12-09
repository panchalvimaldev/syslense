using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;

namespace SysLense.Agent.Storage;

/// <summary>
/// SQLite implementation of <see cref="IBatchStore"/>. Cursors are <c>INTEGER PRIMARY KEY AUTOINCREMENT</c> ids, so
/// they are monotonic and never reused after pruning. WAL mode; writes are serialized in-process.
/// </summary>
internal sealed class SqliteBatchStore : IBatchStore, IDisposable
{
    private const int SchemaVersion = 1;
    private const int DeleteChunk = 5000;

    private readonly string _connectionString;
    private readonly string _databasePath;
    private readonly TimeSpan _retention;
    private readonly long _maxBytes;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private volatile bool _initialized;

    public SqliteBatchStore(string databasePath, TimeSpan retention, long maxBytes)
    {
        _databasePath = databasePath;
        _retention = retention;
        _maxBytes = maxBytes;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = true,
            DefaultTimeout = 30,
        }.ToString();
    }

    public string DatabasePath => _databasePath;

    public async Task<long> AppendAsync(string kind, DateTime createdUtc, string payloadJson, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO batches(kind, created_utc, payload) VALUES ($kind, $created, $payload) RETURNING id;";
            cmd.Parameters.AddWithValue("$kind", kind);
            cmd.Parameters.AddWithValue("$created", ToUnixMs(createdUtc));
            cmd.Parameters.AddWithValue("$payload", payloadJson);
            var id = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return Convert.ToInt64(id, CultureInfo.InvariantCulture);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<StoredBatchPage> ReadAsync(long sinceCursor, IReadOnlyCollection<string>? kinds, int limit,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sinceCursor);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        await using var conn = await OpenAsync(cancellationToken).ConfigureAwait(false);

        var items = new List<StoredBatch>(Math.Min(limit, 1024));
        await using (var cmd = conn.CreateCommand())
        {
            var sql = new StringBuilder("SELECT id, kind, created_utc, payload FROM batches WHERE id > $since");
            if (kinds is { Count: > 0 })
            {
                sql.Append(" AND kind IN (");
                var i = 0;
                foreach (var kind in kinds)
                {
                    var p = string.Create(CultureInfo.InvariantCulture, $"$k{i}");
                    sql.Append(i == 0 ? p : "," + p);
                    cmd.Parameters.AddWithValue(p, kind);
                    i++;
                }

                sql.Append(')');
            }

            sql.Append(" ORDER BY id LIMIT $take;");
            cmd.CommandText = sql.ToString();
            cmd.Parameters.AddWithValue("$since", sinceCursor);
            cmd.Parameters.AddWithValue("$take", limit + 1);

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                items.Add(new StoredBatch(reader.GetInt64(0), reader.GetString(1), FromUnixMs(reader.GetInt64(2)),
                    reader.GetString(3)));
            }
        }

        var hasMore = items.Count > limit;
        if (hasMore)
        {
            items.RemoveAt(items.Count - 1);
        }

        var (oldest, latest) = await GetCursorRangeAsync(conn, cancellationToken).ConfigureAwait(false);
        return new StoredBatchPage(items, hasMore, oldest, latest);
    }

    public async Task<StorageStats> GetStatsAsync(CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var conn = await OpenAsync(cancellationToken).ConfigureAwait(false);

        var used = await GetUsedBytesAsync(conn, cancellationToken).ConfigureAwait(false);
        var (oldest, latest) = await GetCursorRangeAsync(conn, cancellationToken).ConfigureAwait(false);
        var count = await ScalarLongAsync(conn, "SELECT COUNT(*) FROM batches;", cancellationToken).ConfigureAwait(false);
        var oldestTs = await ScalarNullableLongAsync(conn, "SELECT MIN(created_utc) FROM batches;", cancellationToken).ConfigureAwait(false);
        var newestTs = await ScalarNullableLongAsync(conn, "SELECT MAX(created_utc) FROM batches;", cancellationToken).ConfigureAwait(false);
        var lastPull = await ScalarNullableLongAsync(conn,
            "SELECT MAX(ts_utc) FROM pull_audit WHERE status = 200 AND path LIKE '/v1/batches%';", cancellationToken).ConfigureAwait(false);

        return new StorageStats(used, FileBytes(), count, oldest, latest,
            oldestTs is { } o ? FromUnixMs(o) : null,
            newestTs is { } n ? FromUnixMs(n) : null,
            lastPull is { } l ? FromUnixMs(l) : null);
    }

    public async Task<PruneResult> PruneAsync(DateTime nowUtc, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(cancellationToken).ConfigureAwait(false);
            var cutoff = ToUnixMs(nowUtc - _retention);

            long byAge = 0;
            int deleted;
            do
            {
                deleted = await ExecuteAsync(conn,
                    "DELETE FROM batches WHERE id IN (SELECT id FROM batches WHERE created_utc < $cutoff ORDER BY id LIMIT $n);",
                    cancellationToken, ("$cutoff", cutoff), ("$n", DeleteChunk)).ConfigureAwait(false);
                byAge += deleted;
            }
            while (deleted == DeleteChunk);

            await ExecuteAsync(conn, "DELETE FROM pull_audit WHERE ts_utc < $cutoff;", cancellationToken, ("$cutoff", cutoff))
                .ConfigureAwait(false);

            // Hard size cap: delete oldest batches until the used size is under the cap.
            long bySize = 0;
            var used = await GetUsedBytesAsync(conn, cancellationToken).ConfigureAwait(false);
            for (var pass = 0; used > _maxBytes && pass < 100; pass++)
            {
                var count = await ScalarLongAsync(conn, "SELECT COUNT(*) FROM batches;", cancellationToken).ConfigureAwait(false);
                if (count == 0)
                {
                    break;
                }

                // Remove roughly the overshoot fraction plus 5% headroom, at least one row.
                var fraction = Math.Min(1.0, ((double)(used - _maxBytes) / used) + 0.05);
                var n = Math.Max(1, (long)Math.Ceiling(count * fraction));
                bySize += await ExecuteAsync(conn,
                    "DELETE FROM batches WHERE id IN (SELECT id FROM batches ORDER BY id LIMIT $n);",
                    cancellationToken, ("$n", n)).ConfigureAwait(false);
                used = await GetUsedBytesAsync(conn, cancellationToken).ConfigureAwait(false);
            }

            if (byAge + bySize > 0)
            {
                await ExecuteAsync(conn, "PRAGMA incremental_vacuum;", cancellationToken).ConfigureAwait(false);
                await ExecuteAsync(conn, "PRAGMA wal_checkpoint(TRUNCATE);", cancellationToken).ConfigureAwait(false);
            }

            return new PruneResult(byAge, bySize, used);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task AppendAuditAsync(PullAuditEntry entry, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await ExecuteAsync(conn,
                "INSERT INTO pull_audit(ts_utc, remote, path, status, items) VALUES ($ts, $remote, $path, $status, $items);",
                cancellationToken,
                ("$ts", ToUnixMs(entry.TimestampUtc)),
                ("$remote", entry.RemoteAddress),
                ("$path", entry.Path.Length > 256 ? entry.Path[..256] : entry.Path),
                ("$status", entry.StatusCode),
                ("$items", entry.Items)).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<string?> GetStateAsync(string key, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var conn = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM collector_state WHERE key = $key;";
        cmd.Parameters.AddWithValue("$key", key);
        return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }

    public async Task CommitAsync(IReadOnlyList<PendingBatch> batches, IReadOnlyDictionary<string, string> state,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(batches);
        ArgumentNullException.ThrowIfNull(state);
        if (batches.Count == 0 && state.Count == 0)
        {
            return;
        }

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            foreach (var b in batches)
            {
                await ExecuteAsync(conn, "INSERT INTO batches(kind, created_utc, payload) VALUES ($kind, $created, $payload);",
                    cancellationToken, ("$kind", b.Kind), ("$created", ToUnixMs(b.CreatedUtc)), ("$payload", b.PayloadJson)).ConfigureAwait(false);
            }

            foreach (var (key, value) in state)
            {
                await ExecuteAsync(conn, "INSERT INTO collector_state(key, value) VALUES ($key, $value) ON CONFLICT(key) DO UPDATE SET value = excluded.value;",
                    cancellationToken, ("$key", key), ("$value", value)).ConfigureAwait(false);
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public void Dispose()
    {
        _writeLock.Dispose();
    }

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (_initialized)
        {
            return;
        }

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return;
            }

            var dir = Path.GetDirectoryName(_databasePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            await using var conn = await OpenAsync(cancellationToken).ConfigureAwait(false);
            var hasSchema = await ScalarLongAsync(conn,
                "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'batches';", cancellationToken).ConfigureAwait(false) > 0;
            if (!hasSchema)
            {
                // Must be set before the first table is created to take effect.
                await ExecuteAsync(conn, "PRAGMA auto_vacuum = INCREMENTAL;", cancellationToken).ConfigureAwait(false);
            }

            await ExecuteAsync(conn, "PRAGMA journal_mode = WAL;", cancellationToken).ConfigureAwait(false);
            await ExecuteAsync(conn, """
                CREATE TABLE IF NOT EXISTS batches (
                    id          INTEGER PRIMARY KEY AUTOINCREMENT,
                    kind        TEXT    NOT NULL,
                    created_utc INTEGER NOT NULL,
                    payload     TEXT    NOT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_batches_created ON batches(created_utc);
                CREATE INDEX IF NOT EXISTS ix_batches_kind_id ON batches(kind, id);
                CREATE TABLE IF NOT EXISTS pull_audit (
                    id          INTEGER PRIMARY KEY AUTOINCREMENT,
                    ts_utc      INTEGER NOT NULL,
                    remote      TEXT,
                    path        TEXT    NOT NULL,
                    status      INTEGER NOT NULL,
                    items       INTEGER NOT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_pull_audit_ts ON pull_audit(ts_utc);
                CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS collector_state (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                """, cancellationToken).ConfigureAwait(false);
            await ExecuteAsync(conn, "INSERT OR IGNORE INTO meta(key, value) VALUES ('schema_version', $v);",
                cancellationToken, ("$v", SchemaVersion.ToString(CultureInfo.InvariantCulture))).ConfigureAwait(false);

            _initialized = true;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var conn = new SqliteConnection(_connectionString);
        try
        {
            await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
            await ExecuteAsync(conn, "PRAGMA synchronous = NORMAL;", cancellationToken).ConfigureAwait(false);
            return conn;
        }
        catch
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private long FileBytes()
    {
        long total = 0;
        foreach (var path in new[] { _databasePath, _databasePath + "-wal" })
        {
            var fi = new FileInfo(path);
            if (fi.Exists)
            {
                total += fi.Length;
            }
        }

        return total;
    }

    private static async Task<(long Oldest, long Latest)> GetCursorRangeAsync(SqliteConnection conn,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT COALESCE((SELECT MIN(id) FROM batches), 0),
                   COALESCE((SELECT seq FROM sqlite_sequence WHERE name = 'batches'), 0);
            """;
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    private static async Task<long> GetUsedBytesAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        var pages = await ScalarLongAsync(conn, "PRAGMA page_count;", cancellationToken).ConfigureAwait(false);
        var free = await ScalarLongAsync(conn, "PRAGMA freelist_count;", cancellationToken).ConfigureAwait(false);
        var size = await ScalarLongAsync(conn, "PRAGMA page_size;", cancellationToken).ConfigureAwait(false);
        return (pages - free) * size;
    }

    private static async Task<long> ScalarLongAsync(SqliteConnection conn, string sql, CancellationToken cancellationToken) =>
        await ScalarNullableLongAsync(conn, sql, cancellationToken).ConfigureAwait(false) ?? 0;

    private static async Task<long?> ScalarNullableLongAsync(SqliteConnection conn, string sql, CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        var value = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is null or DBNull ? null : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    private static async Task<int> ExecuteAsync(SqliteConnection conn, string sql, CancellationToken cancellationToken,
        params (string Name, object? Value)[] parameters)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in parameters)
        {
            cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        }

        return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static long ToUnixMs(DateTime utc) =>
        new DateTimeOffset(DateTime.SpecifyKind(utc.Kind == DateTimeKind.Local ? utc.ToUniversalTime() : utc, DateTimeKind.Utc))
            .ToUnixTimeMilliseconds();

    internal static DateTime FromUnixMs(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;
}
