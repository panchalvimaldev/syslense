using System.Globalization;
using SysLense.Contracts.Payloads;
using SysLense.Core.Formatting;
using SysLense.Core.Timeline;
using SysLense.Core.Toolbox;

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

/// <summary><c>iis_requests_window(from,to,site?)</c>: slowest requests, URLs using most time, busiest clients.</summary>
internal sealed class IisRequestsWindowCheck(ToolboxContext context) : IisCheck(context)
{
    public override string Name => "iis_requests_window";

    public override string Description => "In a window: the slowest requests, the URLs using the most total time and the busiest client IPs.";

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
            + (clients.Count > 0 ? $"; busiest client {clients[0].Client} ({Units.Count(clients[0].Requests)} requests)." : ".");
        return Ok(summary, new { Window = range, Site = site is null ? null : SiteName(sites, site.Value), TopUrls = urls, TopClients = clients, Slowest = slowest },
            notes2);
    }
}

/// <summary><c>iis_scanners(from,to)</c>: clients with many 404s and what they probed for.</summary>
internal sealed class IisScannersCheck(ToolboxContext context) : IisCheck(context)
{
    /// <summary>Clients with fewer "not found" answers than this are not listed.</summary>
    public const int MinNotFound = 20;

    public override string Name => "iis_scanners";

    public override string Description => "Client IPs with many 404s, sample paths, and probing for backup/archive files, hidden files and admin pages.";

    public override IReadOnlyList<CheckParameter> Parameters => [CheckParameters.Window, CheckParameters.Top];

    public override async Task<CheckResult> RunAsync(CheckRequest request, CancellationToken cancellationToken)
    {
        var (range, notes) = Context.Window(request);
        var top = CheckLimits.Top(request);
        var ct = cancellationToken;
        var sites = await SitesAsync(ct).ConfigureAwait(false);
        var any = await Context.Store.ReadAsync("""
            SELECT COUNT(*)::BIGINT FROM iis_clients WHERE agent_id = $id AND minute_utc >= $from AND minute_utc < $to;
            """, r => r.GetInt64(0), ct, ("id", Context.AgentId), ("from", range.FromUtc), ("to", range.ToUtc)).ConfigureAwait(false);
        if (any[0] == 0)
        {
            return NoIis(sites, range);
        }

        var clients = (await Context.Store.GetIisTopClientsAsync(Context.AgentId, range, Storage.IisClientOrder.NotFound, top, ct).ConfigureAwait(false))
            .Where(c => c.Status404 >= MinNotFound)
            .Select(c => new
            {
                c.Client, c.Count, NotFound = c.Status404, NotFoundPct = c.Count > 0 ? Math.Round(100.0 * c.Status404 / c.Count, 1) : 0,
                c.FirstUtc, c.LastUtc, c.UserAgent, SamplePaths = c.TopUrls.Select(u => u.Url).ToList(),
                Probing = c.TopUrls.Select(u => ScannerPaths.Classify(u.Url)).OfType<string>().Distinct().ToList(),
            }).ToList();

        // Paths answered with 4xx, classified (backup/archive files, hidden files, admin pages).
        var paths = await Context.Store.ReadAsync("""
            SELECT url, SUM(s4xx)::BIGINT AS e FROM iis_requests
            WHERE agent_id = $id AND url IS NOT NULL AND minute_utc >= $from AND minute_utc < $to AND s4xx > 0
            GROUP BY url ORDER BY e DESC LIMIT 1000;
            """, r => (Url: r.GetString(0), Errors: r.GetInt64(1)), ct, ("id", Context.AgentId), ("from", range.FromUtc), ("to", range.ToUtc)).ConfigureAwait(false);
        var probing = paths.Select(p => (p.Url, p.Errors, Kind: ScannerPaths.Classify(p.Url))).Where(p => p.Kind is not null)
            .GroupBy(p => p.Kind!)
            .Select(g => new { Kind = g.Key, Requests = g.Sum(p => p.Errors), Paths = g.Count(), Samples = g.Take(5).Select(p => p.Url).ToList() })
            .OrderByDescending(g => g.Requests).ToList();

        var summary = clients.Count == 0 && probing.Count == 0
            ? $"No client had {MinNotFound} or more 404s and no probing paths were seen {Describe(range)}."
            : string.Create(CultureInfo.InvariantCulture,
                $"{clients.Count} client(s) with {MinNotFound}+ 404s {Describe(range)}")
              + (clients.Count > 0 ? $" (most: {clients[0].Client}, {Units.Count(clients[0].NotFound)})" : string.Empty)
              + (probing.Count > 0 ? "; probing seen for " + string.Join(", ", probing.Select(p => p.Kind)) + "." : ".");
        return Ok(summary, new { Window = range, Clients = clients, Probing = probing }, notes);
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
