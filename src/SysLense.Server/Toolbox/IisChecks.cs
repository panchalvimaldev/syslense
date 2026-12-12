using System.Globalization;
using Microsoft.Extensions.Options;
using SysLense.Contracts.Payloads;
using SysLense.Core.Formatting;
using SysLense.Core.Timeline;
using SysLense.Core.Toolbox;
using SysLense.Server.Configuration;

namespace SysLense.Server.Toolbox;

/// <summary>Shared IIS helpers: the latest sites snapshot and the optional site filter.</summary>
internal abstract class IisCheck(ToolboxContext context) : StoreCheck(context)
{
    protected static readonly CheckParameter SiteParameter = new("site", CheckParameterKind.Site, false, "Site name or id; default all sites.");

    protected Task<IisSitesPayload?> SitesAsync(CancellationToken ct) => Context.Store.GetLatestIisSitesAsync(Context.AgentId, ct);

    /// <summary>The site id for a name or id (null = all sites). Throws <see cref="ArgumentException"/> for an unknown site.</summary>
    protected static int? ResolveSite(IisSitesPayload? sites, string? site)
    {
        if (string.IsNullOrWhiteSpace(site))
        {
            return null;
        }

        var match = sites?.Sites.FirstOrDefault(s => string.Equals(s.Name, site.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            return match.SiteId;
        }

        return int.TryParse(site, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)
            ? id
            : throw new ArgumentException($"There is no IIS site named \"{site}\".", nameof(site));
    }

    protected static string SiteName(IisSitesPayload? sites, int siteId) =>
        sites?.Sites.FirstOrDefault(s => s.SiteId == siteId)?.Name ?? $"site {siteId.ToString(CultureInfo.InvariantCulture)}";

    protected CheckResult NoIis(IisSitesPayload? sites, TimeRange range) => sites is { IisInstalled: false }
        ? Unavailable("IIS is not installed on this server.")
        : Unavailable($"No IIS requests were collected {Describe(range)}.");
}

/// <summary><c>iis_traffic(from,to)</c>: requests and bytes per day, busiest hours, per site.</summary>
internal sealed class IisTrafficCheck(ToolboxContext context) : IisCheck(context)
{
    public override string Name => "iis_traffic";

    public override string Description => "Requests and GB per day, the busiest hours and requests per site; warns when byte fields are not logged.";

    public override IReadOnlyList<CheckParameter> Parameters => [CheckParameters.Window, CheckParameters.Top];

    public override async Task<CheckResult> RunAsync(CheckRequest request, CancellationToken cancellationToken)
    {
        var (range, windowNotes) = Context.Window(request);
        var top = CheckLimits.Top(request);
        var store = Context.Store;
        var ct = cancellationToken;
        (string, object?)[] p = [("id", Context.AgentId), ("from", range.FromUtc), ("to", range.ToUtc)];
        var sites = await SitesAsync(ct).ConfigureAwait(false);

        var days = await store.ReadAsync("""
            SELECT date_trunc('day', minute_utc) AS d, SUM(count)::BIGINT, SUM(s5xx)::BIGINT, SUM(bytes_sent)::BIGINT, SUM(bytes_received)::BIGINT
            FROM iis_requests WHERE agent_id = $id AND url IS NULL AND minute_utc >= $from AND minute_utc < $to GROUP BY d ORDER BY d;
            """, r => new { DayUtc = DateOnly.FromDateTime(r.GetDateTime(0)), Requests = r.GetInt64(1), ServerErrors = r.GetInt64(2),
                SentBytes = r.Long(3), ReceivedBytes = r.Long(4), SentGb = r.Long(3) is { } b ? Math.Round(b / 1e9, 3) : (double?)null }, ct, p)
            .ConfigureAwait(false);
        if (days.Sum(d => d.Requests) == 0)
        {
            return NoIis(sites, range);
        }

        var hours = await store.ReadAsync("""
            SELECT date_trunc('hour', minute_utc) AS h, SUM(count)::BIGINT AS n, SUM(bytes_sent)::BIGINT, MAX(time_p95_ms)
            FROM iis_requests WHERE agent_id = $id AND url IS NULL AND minute_utc >= $from AND minute_utc < $to
            GROUP BY h ORDER BY n DESC, h LIMIT $n;
            """, r => new { HourUtc = r.Utc(0), Requests = r.GetInt64(1), PerSecond = Math.Round(r.GetInt64(1) / 3600.0, 2), SentBytes = r.Long(2),
                WorstP95Ms = r.Double(3) }, ct, [.. p, ("n", (long)top)]).ConfigureAwait(false);
        var perSite = await store.ReadAsync("""
            SELECT site_id, SUM(count)::BIGINT AS n, SUM(s4xx)::BIGINT, SUM(s5xx)::BIGINT, SUM(bytes_sent)::BIGINT, SUM(time_sum_ms),
                   SUM(CASE WHEN time_sum_ms IS NOT NULL THEN count ELSE 0 END)::BIGINT
            FROM iis_requests WHERE agent_id = $id AND url IS NULL AND minute_utc >= $from AND minute_utc < $to
            GROUP BY site_id ORDER BY n DESC;
            """, r => new { SiteId = r.GetInt32(0), Site = SiteName(sites, r.GetInt32(0)), Requests = r.GetInt64(1), ClientErrors = r.GetInt64(2),
                ServerErrors = r.GetInt64(3), SentBytes = r.Long(4), AvgMs = r.Double(5) is { } t && r.GetInt64(6) > 0 ? Math.Round(t / r.GetInt64(6), 1) : (double?)null },
            ct, p).ConfigureAwait(false);

        var notes = windowNotes.ToList();
        var noBytes = perSite.Where(s => s.Requests > 0 && s.SentBytes is null).Select(s => s.Site).ToList();
        noBytes.AddRange(sites?.Sites.Where(s => s.LoggingEnabled && !s.ConfiguredFields.Contains("sc-bytes", StringComparer.OrdinalIgnoreCase))
            .Select(s => s.Name).Where(n => !noBytes.Contains(n)) ?? []);
        if (noBytes.Count > 0)
        {
            notes.Add($"These sites do not log bytes sent (sc-bytes), so their traffic volume is missing: {string.Join(", ", noBytes)}.");
        }

        long requests = days.Sum(d => d.Requests);
        var sent = days.Sum(d => d.SentBytes ?? 0);
        var summary = string.Create(CultureInfo.InvariantCulture,
            $"{Units.Count(requests)} requests {Describe(range)}, {Units.Bytes(sent)} sent; busiest hour {hours[0].HourUtc:yyyy-MM-dd HH}:00 UTC ({Units.Count(hours[0].Requests)} requests).");
        return Ok(summary, new { Window = range, Days = days, BusiestHours = hours, Sites = perSite }, notes);
    }
}

/// <summary>
/// <c>iis_requests_window(from,to,site?)</c>: slowest requests, URLs using most time, busiest clients, request storms (one
/// client calling one URL very often in a short time) and URLs that are always called together.
/// </summary>
internal sealed class IisRequestsWindowCheck(ToolboxContext context, IOptionsMonitor<ServerOptions> options) : IisCheck(context)
{
    /// <summary>The URLs considered for "called together": the most requested ones.</summary>
    private const int TogetherUrls = 40;

    public override string Name => "iis_requests_window";

    public override string Description =>
        "In a window: the slowest requests, the URLs using the most total time, the busiest client IPs, request storms (one client calling one URL hundreds of times in minutes) and URLs always called together.";

    public override IReadOnlyList<CheckParameter> Parameters => [CheckParameters.Window, SiteParameter, CheckParameters.Top];

    public override async Task<CheckResult> RunAsync(CheckRequest request, CancellationToken cancellationToken)
    {
        var (range, notes) = Context.Window(request);
        var top = CheckLimits.Top(request);
        var ct = cancellationToken;
        var sites = await SitesAsync(ct).ConfigureAwait(false);
        var site = ResolveSite(sites, request.Site);
        var siteFilter = site is null ? string.Empty : "AND site_id = $site";
        var p = new List<(string, object?)> { ("id", Context.AgentId), ("from", range.FromUtc), ("to", range.ToUtc), ("n", (long)top) };
        if (site is not null)
        {
            p.Add(("site", site.Value));
        }

        var urls = await Context.Store.ReadAsync($"""
            SELECT site_id, method, url, SUM(count)::BIGINT AS n, SUM(s4xx)::BIGINT, SUM(s5xx)::BIGINT, SUM(time_sum_ms) AS t,
                   SUM(CASE WHEN time_sum_ms IS NOT NULL THEN count ELSE 0 END)::BIGINT, MAX(time_max_ms), SUM(bytes_sent)::BIGINT
            FROM iis_requests WHERE agent_id = $id AND url IS NOT NULL AND minute_utc >= $from AND minute_utc < $to {siteFilter}
            GROUP BY site_id, method, url ORDER BY t DESC NULLS LAST, n DESC, url LIMIT $n;
            """, r => new
            {
                Site = SiteName(sites, r.GetInt32(0)), Method = r.GetString(1), Url = r.GetString(2), Requests = r.GetInt64(3), ClientErrors = r.GetInt64(4),
                ServerErrors = r.GetInt64(5), TotalSeconds = r.Double(6) is { } t ? Math.Round(t / 1000, 1) : (double?)null,
                AvgMs = r.Double(6) is { } s && r.GetInt64(7) > 0 ? Math.Round(s / r.GetInt64(7), 1) : (double?)null, MaxMs = r.Double(8), SentBytes = r.Long(9),
            }, ct, [.. p]).ConfigureAwait(false);
        if (urls.Count == 0)
        {
            return NoIis(sites, range);
        }

        var clients = await Context.Store.ReadAsync($"""
            SELECT client, SUM(count)::BIGINT AS n, SUM(s4xx)::BIGINT, SUM(s5xx)::BIGINT, SUM(time_sum_ms), SUM(bytes_sent)::BIGINT,
                   arg_max(user_agent, count), MIN(minute_utc), MAX(minute_utc)
            FROM iis_clients WHERE agent_id = $id AND minute_utc >= $from AND minute_utc < $to {siteFilter}
            GROUP BY client ORDER BY n DESC, client LIMIT $n;
            """, r => new
            {
                Client = r.GetString(0), Requests = r.GetInt64(1), ClientErrors = r.GetInt64(2), ServerErrors = r.GetInt64(3),
                TotalSeconds = r.Double(4) is { } t ? Math.Round(t / 1000, 1) : (double?)null, SentBytes = r.Long(5), UserAgent = r.Str(6),
                FirstUtc = r.Utc(7), LastUtc = r.Utc(8),
            }, ct, [.. p]).ConfigureAwait(false);
        var slowest = await Context.Store.ReadAsync($"""
            SELECT ts_utc, site_id, method, uri_stem, status, substatus, time_taken_ms, bytes_sent, client
            FROM iis_samples WHERE agent_id = $id AND ts_utc >= $from AND ts_utc < $to AND time_taken_ms IS NOT NULL {siteFilter}
            ORDER BY time_taken_ms DESC, ts_utc DESC LIMIT $n;
            """, r => new
            {
                TimeUtc = r.Utc(0), Site = SiteName(sites, r.GetInt32(1)), Method = r.GetString(2), Url = r.GetString(3), Status = r.GetInt32(4),
                SubStatus = r.GetInt32(5), TimeTakenMs = r.GetInt32(6), SentBytes = r.Long(7), Client = r.Str(8),
            }, ct, [.. p]).ConfigureAwait(false);

        var rule = options.CurrentValue.Toolbox;
        var storms = await StormsAsync(range, siteFilter, [.. p], rule, top, ct).ConfigureAwait(false);
        var together = await TogetherAsync(siteFilter, [.. p], rule, top, ct).ConfigureAwait(false);

        var notes2 = notes.ToList();
        if (urls.All(u => u.TotalSeconds is null))
        {
            notes2.Add("time-taken is not logged, so URLs are ranked by request count.");
        }

        var first = urls[0];
        var summary = string.Create(CultureInfo.InvariantCulture, $"{Describe(range)}: ")
            + (first.TotalSeconds is { } secs
                ? string.Create(CultureInfo.InvariantCulture, $"{first.Method} {first.Url} used the most time ({secs:0.#} s over {Units.Count(first.Requests)} requests)")
                : $"{first.Method} {first.Url} was called most ({Units.Count(first.Requests)} requests)")
            + (clients.Count > 0 ? $"; busiest client {clients[0].Client} ({Units.Count(clients[0].Requests)} requests)" : string.Empty)
            + (storms.Count > 0 ? string.Create(CultureInfo.InvariantCulture, $"; {storms.Count} request storm(s), worst {storms[0].Client} → {storms[0].Url} ({Units.Count(storms[0].Calls)} calls in {storms[0].Minutes} min)") : string.Empty)
            + ".";
        return Ok(summary, new
        {
            Window = range, Site = site is null ? null : SiteName(sites, site.Value), TopUrls = urls, TopClients = clients, Slowest = slowest,
            StormRule = new { rule.StormMinCalls, rule.StormWindowMinutes }, Storms = storms, CalledTogether = together,
        }, notes2);
    }

    /// <summary>
    /// Request storms: a client calling one URL at least <see cref="ToolboxOptions.StormMinCalls"/> times within
    /// <see cref="ToolboxOptions.StormWindowMinutes"/> minutes. The storm is the run of busy minutes around the busiest
    /// period; the URL's response times over the run show whether they rose. Counts come from each client's top URLs per
    /// minute, so they are lower bounds.
    /// </summary>
    private async Task<IReadOnlyList<RequestStorm>> StormsAsync(TimeRange range, string siteFilter, (string, object?)[] p, ToolboxOptions rule, int top,
        CancellationToken ct)
    {
        var span = string.Create(CultureInfo.InvariantCulture, $"INTERVAL '{rule.StormWindowMinutes - 1} minutes'");
        var hits = await Context.Store.ReadAsync($$"""
            WITH cu AS (
                SELECT client, minute_utc, j.url AS url, SUM(j.count)::BIGINT AS n
                FROM (SELECT client, minute_utc, unnest(from_json(top_urls, '[{"url":"VARCHAR","count":"BIGINT"}]')) AS j FROM iis_clients
                      WHERE agent_id = $id AND minute_utc >= $from AND minute_utc < $to AND count >= 2 {{siteFilter}})
                GROUP BY client, minute_utc, j.url),
            win AS (
                SELECT client, url, minute_utc, n, SUM(n) OVER (PARTITION BY client, url ORDER BY minute_utc RANGE BETWEEN {{span}} PRECEDING AND CURRENT ROW) AS wn
                FROM cu)
            SELECT client, url, MAX(wn)::BIGINT AS peak, arg_max(minute_utc, wn), SUM(n)::BIGINT
            FROM win GROUP BY client, url HAVING MAX(wn) >= $min ORDER BY peak DESC, client, url LIMIT $n;
            """, r => (Client: r.GetString(0), Url: r.GetString(1), Peak: r.GetInt64(2), PeakEnd: r.Utc(3), Total: r.GetInt64(4)), ct,
            [.. p.Where(x => x.Item1 != "n"), ("min", (long)rule.StormMinCalls), ("n", (long)top)]).ConfigureAwait(false);

        var storms = new List<RequestStorm>();
        foreach (var hit in hits)
        {
            // The client's per-minute calls of this URL in the two hours around the busiest period.
            var around = new TimeRange(Max(range.FromUtc, hit.PeakEnd.AddMinutes(-90)), Min(range.ToUtc, hit.PeakEnd.AddMinutes(60)));
            var minutes = await Context.Store.ReadAsync($$"""
                SELECT minute_utc, SUM(j.count)::BIGINT, arg_max(user_agent, count) FROM (
                    SELECT minute_utc, user_agent, count, unnest(from_json(top_urls, '[{"url":"VARCHAR","count":"BIGINT"}]')) AS j FROM iis_clients
                    WHERE agent_id = $id AND client = $client AND minute_utc >= $from AND minute_utc < $to {{siteFilter}})
                WHERE j.url = $url GROUP BY minute_utc ORDER BY minute_utc;
                """, r => (Minute: r.Utc(0), Calls: r.GetInt64(1), UserAgent: r.Str(2)), ct,
                [.. p.Where(x => x.Item1 is not ("from" or "to" or "n")), ("from", around.FromUtc), ("to", around.ToUtc), ("client", hit.Client), ("url", hit.Url)])
                .ConfigureAwait(false);
            var run = StormRun(minutes.Select(m => (m.Minute, m.Calls)).ToList(), hit.PeakEnd, rule);
            if (run.Count == 0)
            {
                continue;
            }

            var from = run[0].Minute;
            var to = run[^1].Minute.AddMinutes(1);
            var calls = run.Sum(m => m.Calls);
            var times = await Context.Store.ReadAsync($"""
                SELECT minute_utc, SUM(time_sum_ms) / NULLIF(SUM(CASE WHEN time_sum_ms IS NOT NULL THEN count ELSE 0 END), 0), MAX(time_max_ms)
                FROM iis_requests WHERE agent_id = $id AND url = $url AND minute_utc >= $from AND minute_utc < $to {siteFilter}
                GROUP BY minute_utc ORDER BY minute_utc;
                """, r => (Minute: r.Utc(0), AvgMs: r.Double(1), MaxMs: r.Double(2)), ct,
                [.. p.Where(x => x.Item1 is not ("from" or "to" or "n")), ("from", from), ("to", to), ("url", hit.Url)]).ConfigureAwait(false);
            var timed = times.Where(t => t.AvgMs is not null).ToList();
            var edge = Math.Max(1, timed.Count / 3);
            var runMinutes = (int)(to - from).TotalMinutes;
            var otherMinutes = (range.ToUtc - range.FromUtc).TotalMinutes - runMinutes;
            storms.Add(new RequestStorm(
                hit.Client, hit.Url, from, to, runMinutes, calls, hit.Peak, Math.Round(calls / (double)runMinutes, 1),
                otherMinutes > 0 ? Math.Round((hit.Total - calls) / otherMinutes, 2) : 0,
                timed.Count > 0 ? Math.Round(timed.Take(edge).Average(t => t.AvgMs!.Value)) : null,
                timed.Count > 0 ? Math.Round(timed.TakeLast(edge).Average(t => t.AvgMs!.Value)) : null,
                times.Max(t => t.MaxMs), minutes.LastOrDefault(m => m.UserAgent is not null).UserAgent));
        }

        return [.. storms.OrderByDescending(s => s.Calls).ThenBy(s => s.FromUtc)];
    }

    /// <summary>
    /// The minutes of a storm: starting at the busiest period, extended both ways over minutes with at least a quarter of
    /// the storm's average rate, allowing gaps of 2 minutes.
    /// </summary>
    internal static List<(DateTime Minute, long Calls)> StormRun(IReadOnlyList<(DateTime Minute, long Calls)> minutes, DateTime peakEnd, ToolboxOptions rule)
    {
        var busy = Math.Max(2, rule.StormMinCalls / rule.StormWindowMinutes / 4);
        var at = minutes.ToList().FindIndex(m => m.Minute == peakEnd);
        if (at < 0)
        {
            return [];
        }

        int first = at, last = at;
        for (var i = at - 1; i >= 0 && (minutes[first].Minute - minutes[i].Minute).TotalMinutes <= 3; i--)
        {
            if (minutes[i].Calls >= busy)
            {
                first = i;
            }
        }

        for (var i = at + 1; i < minutes.Count && (minutes[i].Minute - minutes[last].Minute).TotalMinutes <= 3; i++)
        {
            if (minutes[i].Calls >= busy)
            {
                last = i;
            }
        }

        return [.. minutes.Skip(first).Take(last - first + 1).Where(m => m.Calls > 0)];
    }

    /// <summary>
    /// URLs that are always called together: called in (nearly) the same minutes, (nearly) as often as each other.
    /// Only the <see cref="TogetherUrls"/> most requested URLs called in at least
    /// <see cref="ToolboxOptions.TogetherMinMinutes"/> minutes are compared.
    /// </summary>
    private async Task<IReadOnlyList<UrlPair>> TogetherAsync(string siteFilter, (string, object?)[] p, ToolboxOptions rule, int top, CancellationToken ct) =>
        await Context.Store.ReadAsync($"""
            WITH u AS (
                SELECT url, minute_utc, SUM(count)::BIGINT AS n, SUM(time_sum_ms) AS t, SUM(CASE WHEN time_sum_ms IS NOT NULL THEN count ELSE 0 END)::BIGINT AS tn
                FROM iis_requests WHERE agent_id = $id AND url IS NOT NULL AND minute_utc >= $from AND minute_utc < $to {siteFilter}
                GROUP BY url, minute_utc),
            per AS (
                SELECT url, COUNT(*)::BIGINT AS mins, SUM(n)::BIGINT AS n, SUM(t) / NULLIF(SUM(tn), 0) AS avg_ms FROM u
                GROUP BY url HAVING COUNT(*) >= $minmins ORDER BY n DESC LIMIT {TogetherUrls}),
            m AS (SELECT u.* FROM u JOIN per USING (url)),
            pairs AS (
                SELECT a.url AS ua, b.url AS ub, COUNT(*)::BIGINT AS both_mins,
                       COUNT(*) FILTER (WHERE abs(a.n - b.n) <= greatest(1, 0.1 * greatest(a.n, b.n)))::BIGINT AS same
                FROM m a JOIN m b ON a.minute_utc = b.minute_utc AND a.url < b.url GROUP BY a.url, b.url)
            SELECT ua, ub, both_mins, pa.mins, pb.mins, pa.n, pb.n, pa.avg_ms, pb.avg_ms
            FROM pairs JOIN per pa ON pa.url = ua JOIN per pb ON pb.url = ub
            WHERE both_mins >= 0.9 * greatest(pa.mins, pb.mins) AND same >= 0.8 * both_mins
            ORDER BY greatest(pa.avg_ms, pb.avg_ms) / NULLIF(least(pa.avg_ms, pb.avg_ms), 0) DESC NULLS LAST, both_mins DESC, ua, ub LIMIT $n;
            """, r =>
            {
                double? a = r.Double(7), b = r.Double(8);
                return new UrlPair(r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5), r.GetInt64(6),
                    a is { } x ? Math.Round(x, 1) : null, b is { } y ? Math.Round(y, 1) : null,
                    a is > 0 && b is > 0 ? Math.Round(Math.Max(a.Value, b.Value) / Math.Min(a.Value, b.Value), 1) : null);
            }, ct, [.. p.Where(x => x.Item1 != "n"), ("minmins", (long)rule.TogetherMinMinutes), ("n", (long)top)]).ConfigureAwait(false);

    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;

    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;
}

/// <summary>One client calling one URL very often in a short time (iis_requests_window).</summary>
/// <param name="Calls">Calls in the storm (lower bound).</param>
/// <param name="PeakCalls">Calls in the busiest sliding period.</param>
/// <param name="PerMinute">Average calls per minute in the storm.</param>
/// <param name="BaselinePerMinute">The client's calls of the URL per minute outside the storm, over the window.</param>
/// <param name="FirstAvgMs">The URL's average response time in the first third of the storm (all clients).</param>
/// <param name="LastAvgMs">… in the last third.</param>
/// <param name="MaxMs">The URL's slowest response during the storm.</param>
internal sealed record RequestStorm(string Client, string Url, DateTime FromUtc, DateTime ToUtc, int Minutes, long Calls, long PeakCalls, double PerMinute,
    double BaselinePerMinute, double? FirstAvgMs, double? LastAvgMs, double? MaxMs, string? UserAgent);

/// <summary>Two URLs called in the same minutes, as often as each other (iis_requests_window).</summary>
/// <param name="SlowerRatio">The slower URL's average time divided by the faster one's.</param>
internal sealed record UrlPair(string UrlA, string UrlB, long MinutesTogether, long MinutesA, long MinutesB, long CallsA, long CallsB, double? AvgMsA,
    double? AvgMsB, double? SlowerRatio);

/// <summary>
/// <c>iis_scanners(from,to)</c>: clients that behave like scanners, and what they probed for. A client counts when, in
/// some period of <see cref="ToolboxOptions.ScannerWindowMinutes"/> minutes, it got at least
/// <see cref="ToolboxOptions.ScannerMinNotFound"/> 404s and at least <see cref="ToolboxOptions.ScannerMinNotFoundPct"/>%
/// of its requests in that period were 404s (D-093).
/// </summary>
internal sealed class IisScannersCheck(ToolboxContext context, IOptionsMonitor<ServerOptions> options) : IisCheck(context)
{
    public override string Name => "iis_scanners";

    public override string Description =>
        "Client IPs that got many 404s in a short time (mostly 404s), sample paths, and probing for backup/archive files, hidden files and admin pages.";

    public override IReadOnlyList<CheckParameter> Parameters => [CheckParameters.Window, CheckParameters.Top];

    public override async Task<CheckResult> RunAsync(CheckRequest request, CancellationToken cancellationToken)
    {
        var (range, notes) = Context.Window(request);
        var top = CheckLimits.Top(request);
        var ct = cancellationToken;
        var rule = options.CurrentValue.Toolbox;
        var sites = await SitesAsync(ct).ConfigureAwait(false);
        (string, object?)[] p = [("id", Context.AgentId), ("from", range.FromUtc), ("to", range.ToUtc)];
        var any = await Context.Store.ReadAsync("""
            SELECT COUNT(*)::BIGINT FROM iis_clients WHERE agent_id = $id AND minute_utc >= $from AND minute_utc < $to;
            """, r => r.GetInt64(0), ct, p).ConfigureAwait(false);
        if (any[0] == 0)
        {
            return NoIis(sites, range);
        }

        // Sliding period ending at each minute with data: the minute itself and the (window − 1) minutes before it.
        var span = string.Create(CultureInfo.InvariantCulture, $"INTERVAL '{rule.ScannerWindowMinutes - 1} minutes'");
        var scanners = await Context.Store.ReadAsync($"""
            WITH per_min AS (
                SELECT client, minute_utc, SUM(count)::BIGINT AS n, SUM(s404)::BIGINT AS nf FROM iis_clients
                WHERE agent_id = $id AND minute_utc >= $from AND minute_utc < $to GROUP BY client, minute_utc),
            win AS (
                SELECT client, minute_utc, SUM(n) OVER w AS wn, SUM(nf) OVER w AS wnf FROM per_min
                WINDOW w AS (PARTITION BY client ORDER BY minute_utc RANGE BETWEEN {span} PRECEDING AND CURRENT ROW)),
            hits AS (
                SELECT client, MAX(wnf) AS peak_nf, arg_max(wn, wnf) AS peak_n, arg_max(minute_utc, wnf) AS peak_end, MIN(minute_utc) AS first_end
                FROM win WHERE wnf >= $minnf AND wnf * 100 >= $pct * wn GROUP BY client),
            totals AS (
                SELECT client, SUM(count)::BIGINT AS n, SUM(s404)::BIGINT AS nf, MIN(minute_utc) AS first_utc, MAX(minute_utc) AS last_utc,
                       arg_max(user_agent, count) AS ua
                FROM iis_clients WHERE agent_id = $id AND minute_utc >= $from AND minute_utc < $to AND client IN (SELECT client FROM hits)
                GROUP BY client)
            SELECT h.client, h.peak_nf::BIGINT, h.peak_n::BIGINT, h.peak_end, h.first_end, t.n, t.nf, t.first_utc, t.last_utc, t.ua
            FROM hits h JOIN totals t USING (client)
            ORDER BY h.peak_nf DESC, h.client LIMIT $n;
            """, r => (Client: r.GetString(0), PeakNotFound: r.GetInt64(1), PeakRequests: r.GetInt64(2), PeakEndUtc: r.Utc(3), FirstEndUtc: r.Utc(4),
                Requests: r.GetInt64(5), NotFound: r.GetInt64(6), FirstUtc: r.Utc(7), LastUtc: r.Utc(8), UserAgent: r.Str(9)), ct,
            [.. p, ("minnf", (long)rule.ScannerMinNotFound), ("pct", (long)rule.ScannerMinNotFoundPct), ("n", (long)top)]).ConfigureAwait(false);

        var urls = await Context.Store.GetIisClientTopUrlsAsync(Context.AgentId, range, [.. scanners.Select(s => s.Client)], 5, ct).ConfigureAwait(false);
        var clients = scanners.Select(s => new
        {
            s.Client, s.Requests, s.NotFound, NotFoundPct = s.Requests > 0 ? Math.Round(100.0 * s.NotFound / s.Requests, 1) : 0,
            WorstPeriod = new
            {
                FromUtc = s.PeakEndUtc.AddMinutes(-(rule.ScannerWindowMinutes - 1)), ToUtc = s.PeakEndUtc.AddMinutes(1), NotFound = s.PeakNotFound,
                Requests = s.PeakRequests,
            },
            FirstFlaggedUtc = s.FirstEndUtc, s.FirstUtc, s.LastUtc, s.UserAgent,
            SamplePaths = urls[s.Client].Select(u => u.Url).ToList(),
            Probing = urls[s.Client].Select(u => ScannerPaths.Classify(u.Url)).OfType<string>().Distinct().ToList(),
        }).ToList();

        // Paths answered with 4xx, classified (backup/archive files, hidden files, admin pages).
        var paths = await Context.Store.ReadAsync("""
            SELECT url, SUM(s4xx)::BIGINT AS e FROM iis_requests
            WHERE agent_id = $id AND url IS NOT NULL AND minute_utc >= $from AND minute_utc < $to AND s4xx > 0
            GROUP BY url ORDER BY e DESC LIMIT 1000;
            """, r => (Url: r.GetString(0), Errors: r.GetInt64(1)), ct, p).ConfigureAwait(false);
        var probing = paths.Select(x => (x.Url, x.Errors, Kind: ScannerPaths.Classify(x.Url))).Where(x => x.Kind is not null)
            .GroupBy(x => x.Kind!)
            .Select(g => new { Kind = g.Key, Requests = g.Sum(x => x.Errors), Paths = g.Count(), Samples = g.Take(5).Select(x => x.Url).ToList() })
            .OrderByDescending(g => g.Requests).ToList();

        var ruleText = string.Create(CultureInfo.InvariantCulture,
            $"{rule.ScannerMinNotFound}+ 404s within {rule.ScannerWindowMinutes} minutes, {rule.ScannerMinNotFoundPct}%+ of their requests");
        var summary = clients.Count == 0 && probing.Count == 0
            ? $"No scanner-like clients ({ruleText}) and no probing paths {Describe(range)}."
            : string.Create(CultureInfo.InvariantCulture, $"{clients.Count} scanner-like client(s) ({ruleText}) {Describe(range)}")
              + (clients.Count > 0 ? $" (most: {clients[0].Client}, {Units.Count(clients[0].WorstPeriod.NotFound)} 404s in {rule.ScannerWindowMinutes} min)" : string.Empty)
              + (probing.Count > 0 ? "; probing seen for " + string.Join(", ", probing.Select(x => x.Kind)) + "." : ".");
        return Ok(summary, new { Window = range, Rule = rule, Clients = clients, Probing = probing }, notes);
    }
}

/// <summary><c>iis_config</c>: sites, bindings, log fields and risky extensions that are not filtered.</summary>
internal sealed class IisConfigCheck(ToolboxContext context) : IisCheck(context)
{
    public override string Name => "iis_config";

    public override string Description => "Sites, bindings (including bare-IP and all-unassigned), log fields, and risky file extensions not blocked by request filtering.";

    public override IReadOnlyList<CheckParameter> Parameters => [];

    public override async Task<CheckResult> RunAsync(CheckRequest request, CancellationToken cancellationToken)
    {
        var sites = await SitesAsync(cancellationToken).ConfigureAwait(false);
        if (sites is null)
        {
            return Unavailable("The IIS configuration has not been collected yet.");
        }

        if (!sites.IisInstalled)
        {
            return Unavailable(sites.Problem ?? "IIS is not installed on this server.");
        }

        var list = sites.Sites.Select(s => new
        {
            s.SiteId, s.Name, s.LogFormat, s.LoggingEnabled, s.LogDirectory, LogFields = s.ConfiguredFields, s.MissingUsefulFields, s.Problem,
            Bindings = s.Bindings?.Select(b => new { b.Protocol, b.BindingInformation, Note = BindingNote(b) }).ToList(),
            RequestFiltering = s.RequestFiltering is { } f
                ? new { f.AllowUnlisted, f.DeniedExtensions, f.AllowedExtensions, RiskyNotFiltered = RiskyExtensions.NotFiltered(f.DeniedExtensions, f.AllowedExtensions, f.AllowUnlisted) }
                : null,
        }).ToList();

        var notes = new List<string> { "Only applicationHost.config is read; request filtering in a site's own web.config is not included." };
        if (sites.Problem is not null)
        {
            notes.Add(sites.Problem);
        }

        var risky = list.Where(s => s.RequestFiltering?.RiskyNotFiltered.Count > 0).Select(s => s.Name).ToList();
        var missing = list.Where(s => s.MissingUsefulFields.Count > 0).Select(s => s.Name).ToList();
        var catchAll = list.Where(s => s.Bindings?.Any(b => b.Note is not null) == true).Select(s => s.Name).ToList();
        var summary = string.Create(CultureInfo.InvariantCulture, $"{list.Count} site(s)")
            + (catchAll.Count > 0 ? $"; bound to all addresses or a bare IP: {string.Join(", ", catchAll)}" : string.Empty)
            + (missing.Count > 0 ? $"; missing useful log fields: {string.Join(", ", missing)}" : string.Empty)
            + (risky.Count > 0 ? $"; risky extensions not filtered: {string.Join(", ", risky)}" : string.Empty) + ".";
        return Ok(summary, new { Sites = list, RiskyExtensions = RiskyExtensions.All }, notes);
    }

    /// <summary>"ip:port:host" bindings without a host name answer every name: on all unassigned addresses (*) or on one IP.</summary>
    internal static string? BindingNote(IisBinding b)
    {
        if (b.Protocol is not ("http" or "https"))
        {
            return null;
        }

        var parts = b.BindingInformation.Split(':');
        if (parts.Length < 3 || parts[^1].Length > 0)
        {
            return null;
        }

        var ip = string.Join(':', parts[..^2]);
        return ip is "*" or "" ? "All unassigned addresses, any host name" : $"Bare IP {ip}, any host name";
    }
}
