using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using SysLense.Contracts;
using SysLense.Contracts.Payloads;
using SysLense.Core.Iis;
using SysLense.Core.Timeline;

namespace SysLense.Server.Storage;

/// <summary>One normalised URL over a window.</summary>
internal sealed record IisUrlSummary(
    int SiteId, string Method, string Url, long Count, long Status4xx, long Status5xx,
    double? TimeSumMs, double? AvgMs, double? MaxMs, double? P95MaxMs, long? BytesSent)
{
    public bool IsOther => Url == "{other}";
}

/// <summary>One client over a window. <see cref="TopUrls"/> counts are lower bounds (top 5 per minute only).</summary>
internal sealed record IisClientSummary(
    string Client, long Count, long Status4xx, long Status404, long Status5xx, double? TimeSumMs, double? MaxMs,
    long? BytesSent, int MaxDistinctUrlsPerMinute, IReadOnlyList<IisUrlCount> TopUrls, string? UserAgent,
    DateTime FirstUtc, DateTime LastUtc, long ActiveMinutes);

internal enum IisClientOrder
{
    Requests,
    Time,
    NotFound,
}

internal enum IisSampleFilter
{
    Slowest,
    ServerErrors,
}

/// <summary>IIS queries (Phase 3). Partial minutes (agent shutdown + restart) are merged by summing counts.</summary>
internal sealed partial class DuckDbStore
{
    /// <summary>All sites' totals per minute (from the site-total rows), for the timeline.</summary>
    public async Task<IReadOnlyList<IisMinuteTotal>> GetIisMinuteTotalsAsync(string agentId, TimeRange range, CancellationToken cancellationToken)
    {
        await using var conn = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = Command(conn, """
            SELECT minute_utc, SUM(count)::BIGINT, SUM(s5xx)::BIGINT, SUM(time_sum_ms),
                   SUM(CASE WHEN time_sum_ms IS NOT NULL THEN count ELSE 0 END)::BIGINT, MAX(time_p95_ms)
            FROM iis_requests
            WHERE agent_id = $id AND url IS NULL AND minute_utc >= $from AND minute_utc < $to
            GROUP BY minute_utc ORDER BY minute_utc;
            """, ("id", agentId), ("from", range.FromUtc), ("to", range.ToUtc));
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var list = new List<IisMinuteTotal>();
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new IisMinuteTotal(Utc(r.GetDateTime(0)), r.GetInt64(1), r.GetInt64(2), NullableDouble(r, 3), r.GetInt64(4), NullableDouble(r, 5)));
        }

        return list;
    }

    /// <summary>URLs ranked by total time-taken (then by count, for sites that do not log time-taken).</summary>
    public async Task<IReadOnlyList<IisUrlSummary>> GetIisTopUrlsAsync(string agentId, TimeRange range, int limit, CancellationToken cancellationToken)
    {
        await using var conn = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = Command(conn, """
            SELECT site_id, method, url, SUM(count)::BIGINT AS n, SUM(s4xx)::BIGINT, SUM(s5xx)::BIGINT, SUM(time_sum_ms) AS t,
                   SUM(CASE WHEN time_sum_ms IS NOT NULL THEN count ELSE 0 END)::BIGINT, MAX(time_max_ms), MAX(time_p95_ms),
                   SUM(bytes_sent)::BIGINT
            FROM iis_requests
            WHERE agent_id = $id AND url IS NOT NULL AND minute_utc >= $from AND minute_utc < $to
            GROUP BY site_id, method, url
            ORDER BY t DESC NULLS LAST, n DESC, url
            LIMIT $n;
            """, ("id", agentId), ("from", range.FromUtc), ("to", range.ToUtc), ("n", (long)limit));
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var list = new List<IisUrlSummary>();
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var sum = NullableDouble(r, 6);
            var timed = r.GetInt64(7);
            list.Add(new IisUrlSummary(r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5),
                sum, sum is { } s && timed > 0 ? s / timed : null, NullableDouble(r, 8), NullableDouble(r, 9), NullableLong(r, 10)));
        }

        return list;
    }

    /// <summary>The busiest clients over the window, with the URLs they called most.</summary>
    public async Task<IReadOnlyList<IisClientSummary>> GetIisTopClientsAsync(string agentId, TimeRange range, IisClientOrder order, int limit,
        CancellationToken cancellationToken)
    {
        var orderBy = order switch
        {
            IisClientOrder.Time => "t DESC NULLS LAST, n DESC",
            IisClientOrder.NotFound => "nf DESC, n DESC",
            _ => "n DESC",
        };

        await using var conn = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var rows = new List<IisClientSummary>();
        await using (var cmd = Command(conn, $"""
            SELECT client, SUM(count)::BIGINT AS n, SUM(s4xx)::BIGINT, SUM(s404)::BIGINT AS nf, SUM(s5xx)::BIGINT, SUM(time_sum_ms) AS t,
                   MAX(time_max_ms), SUM(bytes_sent)::BIGINT, MAX(distinct_urls), arg_max(user_agent, count),
                   MIN(minute_utc), MAX(minute_utc), COUNT(DISTINCT minute_utc)::BIGINT
            FROM iis_clients
            WHERE agent_id = $id AND minute_utc >= $from AND minute_utc < $to
            GROUP BY client
            ORDER BY {orderBy}, client
            LIMIT $n;
            """, ("id", agentId), ("from", range.FromUtc), ("to", range.ToUtc), ("n", (long)limit)))
        {
            await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(new IisClientSummary(r.GetString(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), NullableDouble(r, 5),
                    NullableDouble(r, 6), NullableLong(r, 7), r.GetInt32(8), [], NullableString(r, 9),
                    Utc(r.GetDateTime(10)), Utc(r.GetDateTime(11)), r.GetInt64(12)));
            }
        }

        if (rows.Count == 0)
        {
            return rows;
        }

        var urls = await GetIisClientTopUrlsAsync(agentId, range, [.. rows.Select(c => c.Client)], 5, cancellationToken).ConfigureAwait(false);
        return rows.Select(c => c with { TopUrls = urls[c.Client] }).ToList();
    }

    /// <summary>
    /// For each client, the URLs it called most over the window: its per-minute top URLs (JSON) merged. Counts are
    /// lower bounds (top 5 per minute only).
    /// </summary>
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<IisUrlCount>>> GetIisClientTopUrlsAsync(string agentId, TimeRange range,
        IReadOnlyList<string> clients, int perClient, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(clients);
        var urls = clients.Distinct(StringComparer.Ordinal).ToDictionary(c => c, _ => new Dictionary<string, int>(StringComparer.Ordinal), StringComparer.Ordinal);
        if (urls.Count > 0)
        {
            var names = urls.Keys.Select((c, i) => ($"c{i.ToString(CultureInfo.InvariantCulture)}", (object?)c)).ToList();
            await using var conn = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = Command(conn, $"""
                SELECT client, top_urls FROM iis_clients
                WHERE agent_id = $id AND minute_utc >= $from AND minute_utc < $to AND client IN ({string.Join(", ", names.Select(n => "$" + n.Item1))});
                """, [("id", agentId), ("from", range.FromUtc), ("to", range.ToUtc), .. names]);
            await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var counts = urls[r.GetString(0)];
                foreach (var u in ParseTopUrls(r.GetString(1)))
                {
                    counts[u.Url] = counts.GetValueOrDefault(u.Url) + u.Count;
                }
            }
        }

        return urls.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<IisUrlCount>)kv.Value
            .OrderByDescending(x => x.Value).ThenBy(x => x.Key, StringComparer.Ordinal).Take(perClient)
            .Select(x => new IisUrlCount(x.Key, x.Value)).ToList(), StringComparer.Ordinal);
    }

    /// <summary>Raw request samples: the slowest, or the most recent 5xx.</summary>
    public async Task<IReadOnlyList<IisRequestSample>> GetIisSamplesAsync(string agentId, TimeRange range, IisSampleFilter filter, int limit,
        CancellationToken cancellationToken)
    {
        var (where, orderBy) = filter switch
        {
            IisSampleFilter.ServerErrors => ("AND status >= 500", "ts_utc DESC"),
            _ => ("AND time_taken_ms IS NOT NULL", "time_taken_ms DESC, ts_utc DESC"),
        };

        await using var conn = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = Command(conn, $"""
            SELECT ts_utc, site_id, method, uri_stem, uri_query, host, status, substatus, win32_status, time_taken_ms, bytes_sent,
                   bytes_received, client, user_name, user_agent, reasons
            FROM iis_samples
            WHERE agent_id = $id AND ts_utc >= $from AND ts_utc < $to {where}
            ORDER BY {orderBy}
            LIMIT $n;
            """, ("id", agentId), ("from", range.FromUtc), ("to", range.ToUtc), ("n", (long)limit));
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var list = new List<IisRequestSample>();
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new IisRequestSample(Utc(r.GetDateTime(0)), r.GetInt32(1), r.GetString(2), r.GetString(3), NullableString(r, 4),
                NullableString(r, 5), r.GetInt32(6), r.GetInt32(7), r.GetInt32(8), NullableInt(r, 9),
                NullableLong(r, 10), NullableLong(r, 11), NullableString(r, 12), NullableString(r, 13), NullableString(r, 14),
                r.GetString(15).Split(',', StringSplitOptions.RemoveEmptyEntries)));
        }

        return list;
    }

    /// <summary>The agent's latest IIS sites/configuration snapshot, or null if none was received (or unreadable).</summary>
    public async Task<IisSitesPayload?> GetLatestIisSitesAsync(string agentId, CancellationToken cancellationToken)
    {
        await using var conn = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = Command(conn, "SELECT payload FROM iis_sites WHERE agent_id = $id ORDER BY ts_utc DESC LIMIT 1;", ("id", agentId));
        var json = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        if (json is null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(json, ContractsJsonContext.Default.IisSitesPayload);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IReadOnlyList<IisUrlCount> ParseTopUrls(string json)
    {
        try
        {
            return JsonSerializer.Deserialize(json, ContractsJsonContext.Default.IReadOnlyListIisUrlCount) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static double? NullableDouble(DbDataReader r, int ordinal) => r.IsDBNull(ordinal) ? null : r.GetDouble(ordinal);

    private static int? NullableInt(DbDataReader r, int ordinal) => r.IsDBNull(ordinal) ? null : r.GetInt32(ordinal);

    private static long? NullableLong(DbDataReader r, int ordinal) => r.IsDBNull(ordinal) ? null : r.GetInt64(ordinal);

    private static string? NullableString(DbDataReader r, int ordinal) => r.IsDBNull(ordinal) ? null : r.GetString(ordinal);
}
