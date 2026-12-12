using System.Globalization;
using System.Text;
using SysLense.Core.Iis;
using SysLense.Core.Toolbox;

namespace SysLense.Core.HealthCheck;

/// <summary>Web (IIS) rules: CPU bursts with what caused them, request storms, endpoints called together, scanners, log fields.</summary>
public static partial class HealthRules
{
    /// <summary>Rule id: CPU bursts in business hours.</summary>
    public const string CpuBurstRule = "cpu-burst";
    /// <summary>Rule id: request storms.</summary>
    public const string StormRule = "iis-request-storm";
    /// <summary>Rule id: two endpoints always called together where one is much slower.</summary>
    public const string TogetherRule = "iis-called-together";
    /// <summary>Rule id: scanner IPs probing for backup files.</summary>
    public const string ScannerRule = "iis-scanner";
    /// <summary>Rule id: useful IIS log fields not logged.</summary>
    public const string IisFieldsRule = "iis-log-fields";

    private static IEnumerable<Finding> CpuBursts(HealthContext ctx)
    {
        if (ctx.Data(CheckKeys.SpikesCpu) is not { } data)
        {
            yield break;
        }

        var bursts = data.A("periods")
            .Where(p => p.N("minutes") >= ctx.Settings.CpuBurstMinutes && p.T("fromUtc") is not null && p.T("toUtc") is not null)
            .Select(p => (P: p, From: p.T("fromUtc")!.Value, To: p.T("toUtc")!.Value))
            .Where(b => ctx.BusinessOverlap(b.From, b.To) > TimeSpan.Zero)
            .OrderByDescending(b => (b.P.N("avg") ?? 0) * (b.P.N("minutes") ?? 0)).ToList();
        if (bursts.Count == 0)
        {
            yield break;
        }

        var evidence = new List<string>();
        RunningItem? cause = null;
        foreach (var (p, from, to) in bursts.Take(3))
        {
            var running = MomentRunning(ctx, MomentKinds.CpuBurst, from);
            cause ??= running.Count > 0 ? running[0] : null;
            evidence.Add(Inv($"{ctx.Span(from, to)} ({p.N("minutes"):0} min): CPU averaged {Pct(p.N("avg") ?? 0)}, peak {Pct(p.N("peak") ?? 0)}.")
                + (running.Count > 0 ? " During it: " + string.Join("; ", running.Take(3).Select(r => r.Text)) + "." : string.Empty));
        }

        if (bursts.Count > 3)
        {
            evidence.Add($"{bursts.Count - 3} more burst(s) in business hours.");
        }

        var worst = bursts[0].P;
        yield return new Finding(CpuBurstRule, Key(CpuBurstRule), worst.N("avg") >= 85 || worst.N("minutes") >= 30 ? Severity.High : Severity.Medium,
            Inv($"CPU bursts in business hours: {Plural(bursts.Count, "burst", "bursts")} of {ctx.Settings.CpuBurstPct}% or more for {ctx.Settings.CpuBurstMinutes}+ minutes"),
            evidence,
            "While the CPU is this busy every request and query waits for a turn, so users see slow pages exactly when they are working.",
            cause is not null
                ? $"Start with what ran during the worst burst: {Clip(cause.Text, 100)}."
                : "Find what ran during the worst burst (worst moments section) and make it cheaper or move it out of business hours.",
            ["The worst moments section lists, for each burst, the URLs, clients, queries and jobs that were running."]);
    }

    private static IEnumerable<Finding> RequestStorms(HealthContext ctx)
    {
        var storms = (ctx.Data(CheckKeys.IisRequests)?.A("storms") ?? [])
            .Where(s => (s.N("perMinute") ?? 0) >= 5 * (s.N("baselinePerMinute") ?? 0))
            .Take(3);
        foreach (var s in storms)
        {
            var client = s.S("client") ?? "?";
            var url = s.S("url") ?? "?";
            var from = s.T("fromUtc") ?? ctx.FromUtc;
            var to = s.T("toUtc") ?? from;
            double first = s.N("firstAvgMs") ?? 0, last = s.N("lastAvgMs") ?? 0, max = s.N("maxMs") ?? 0;
            var rising = first > 0 && last >= 2 * first;
            var evidence = new List<string>
            {
                Inv($"{ctx.Span(from, to)}: {C(s.L("calls") ?? 0)} calls in {s.N("minutes"):0} min, about {N(s.N("perMinute") ?? 0)} a minute (outside the storm: {N(s.N("baselinePerMinute") ?? 0)} a minute)."),
            };
            if (first > 0)
            {
                evidence.Add(rising
                    ? $"Response times of {url} rose from {Ms(first)} to {Ms(last)} on average during the storm; the slowest took {Ms(max)}."
                    : $"Response times of {url} averaged {Ms(first)} at the start and {Ms(last)} at the end (slowest {Ms(max)}).");
            }

            if (s.S("userAgent") is { } ua)
            {
                evidence.Add($"Client software: {Clip(ua, 120)}.");
            }

            yield return new Finding(StormRule, Key(StormRule, client, url), rising && max >= 10_000 ? Severity.High : Severity.Medium,
                $"Request storm: {client} called {url} {C(s.L("calls") ?? 0)} times in {s.N("minutes"):0} minutes" + (rising ? " while it kept getting slower" : string.Empty),
                evidence,
                "Hundreds of calls to one URL in minutes from one client usually mean a loop that calls the server once per row or item. Each call costs a request and its queries; when responses slow down, calls pile up and the whole server suffers.",
                $"Ask the owner of {client} to fetch {url} in one call (batch or page the request) or cache the result.",
                [
                    "If the client is not yours, limit its request rate (IIS Dynamic IP Restrictions) or block it.",
                    "The worst moments section shows what else was running at the time.",
                ]);
        }
    }

    private static IEnumerable<Finding> CalledTogether(HealthContext ctx)
    {
        var pairs = (ctx.Data(CheckKeys.IisRequests)?.A("calledTogether") ?? []).Where(p => p.N("slowerRatio") >= ctx.Settings.SlowerRatio).Take(3);
        foreach (var p in pairs)
        {
            double a = p.N("avgMsA") ?? 0, b = p.N("avgMsB") ?? 0;
            var (slow, fast, slowMs, fastMs) = a >= b ? (p.S("urlA"), p.S("urlB"), a, b) : (p.S("urlB"), p.S("urlA"), b, a);
            yield return new Finding(TogetherRule, Key(TogetherRule, p.S("urlA"), p.S("urlB")), slowMs >= 1000 ? Severity.Medium : Severity.Low,
                Inv($"{slow} and {fast} are always called together; {slow} is {p.N("slowerRatio"):0.#}× slower"),
                [
                    Inv($"Called in the same {C(p.L("minutesTogether") ?? 0)} minutes ({C(p.L("callsA") ?? 0)} and {C(p.L("callsB") ?? 0)} calls)."),
                    $"{slow} takes {Ms(slowMs)} on average, {fast} {Ms(fastMs)}.",
                ],
                "Two endpoints that are always called as a pair usually serve the same screen or the same sync step; the slow one sets the pace for both, and often one of them is an older version doing the same work.",
                $"Find out why {slow} takes {p.N("slowerRatio"):0.#}× as long as {fast}; if it returns the same data, stop calling it.",
                ["Compare the queries both endpoints run (the slow query findings and Query Store help)."]);
        }
    }

    private static IEnumerable<Finding> Scanners(HealthContext ctx)
    {
        if (ctx.Data(CheckKeys.IisScanners) is not { } data)
        {
            yield break;
        }

        var clients = data.A("clients").ToList();
        if (clients.Count == 0)
        {
            yield break;
        }

        var kinds = clients.SelectMany(c => c.Strings("probing")).Concat(data.A("probing").Select(p => p.S("kind")).OfType<string>()).Distinct().ToList();
        var exposed = (ctx.Data(CheckKeys.IisConfig)?.A("sites") ?? [])
            .Select(s => (Site: s.S("name") ?? "?", Risky: s.P("requestFiltering") is { } f ? f.Strings("riskyNotFiltered") : []))
            .Where(s => s.Risky.Count > 0).ToList();
        var evidence = clients.Take(5).Select(c =>
        {
            var worst = c.P("worstPeriod");
            return Inv($"{c.S("client")}: {C(c.L("requests") ?? 0)} requests, {C(c.L("notFound") ?? 0)} not found ({N(c.N("notFoundPct") ?? 0)}%), {ctx.Span(c.T("firstUtc") ?? ctx.FromUtc, c.T("lastUtc") ?? ctx.ToUtc)}")
                + (worst is { } w ? Inv($"; worst: {C(w.L("notFound") ?? 0)} 404s in {N(((w.T("toUtc") ?? ctx.ToUtc) - (w.T("fromUtc") ?? ctx.FromUtc)).TotalMinutes)} min") : string.Empty)
                + (c.Strings("samplePaths") is { Count: > 0 } paths ? "; paths like " + string.Join(", ", paths.Take(3)) : string.Empty) + ".";
        }).ToList();
        if (clients.Count > 5)
        {
            evidence.Add($"{clients.Count - 5} more scanner IP(s).");
        }

        evidence.AddRange(exposed.Take(3).Select(s => $"Site {s.Site} does not refuse {string.Join(", ", s.Risky.Take(8))}{(s.Risky.Count > 8 ? " …" : string.Empty)}."));

        var ips = clients.Take(20).Select(c => c.S("client")).OfType<string>().ToList();
        var script = new StringBuilder()
            .AppendLine("# Review first. Run in an elevated PowerShell. SysLense never runs it.")
            .AppendLine("# 1) Block the scanner IPs seen in this period (inbound, all ports).")
            .AppendLine(CultureInfo.InvariantCulture, $"New-NetFirewallRule -DisplayName 'Block web scanners (SysLense finding)' -Direction Inbound -Action Block -RemoteAddress {string.Join(",", ips)}");
        var risky = exposed.SelectMany(s => s.Risky).Where(e => ScannerPaths.BackupExtensions.Contains(e, StringComparer.OrdinalIgnoreCase) || e is ".config" or ".log" or ".env")
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (risky.Count > 0)
        {
            script.AppendLine("# 2) Refuse backup, archive and config file extensions on every site (request filtering, server-wide).");
            foreach (var ext in risky)
            {
                script.AppendLine(CultureInfo.InvariantCulture, $"& \"$env:windir\\system32\\inetsrv\\appcmd.exe\" set config -section:system.webServer/security/requestFiltering /+\"fileExtensions.[fileExtension='{ext}',allowed='false']\" /commit:apphost");
            }
        }

        var backups = kinds.Contains(ScannerPaths.Backup);
        yield return new Finding(ScannerRule, Key(ScannerRule), backups && exposed.Count > 0 ? Severity.High : Severity.Medium,
            $"{Plural(clients.Count, "scanner IP", "scanner IPs")} probed the web server" + (kinds.Count > 0 ? $" for {List(kinds.Select(KindText))}" : string.Empty),
            evidence,
            "Scanners look for backups, database dumps and configuration files left in web folders. If one is there and its extension is not refused, IIS hands it to anyone who asks.",
            exposed.Count > 0
                ? "Make IIS refuse backup, archive and config file extensions, then block the scanner IPs."
                : "Block the scanner IPs at the firewall (IIS already refuses the risky extensions).",
            [
                "Also check the web folders for backup or archive files and move them out.",
                "Scanners change addresses; refusing the extensions protects against all of them, blocking IPs only against these.",
            ],
            script.ToString(), "powershell");
    }

    private static string KindText(string kind) => kind switch
    {
        ScannerPaths.Backup => "backup and archive files",
        ScannerPaths.Hidden => "hidden files (.git, .env, web.config)",
        ScannerPaths.Admin => "admin pages of other platforms",
        _ => kind,
    };

    private static IEnumerable<Finding> IisLogFields(HealthContext ctx)
    {
        foreach (var site in (ctx.Data(CheckKeys.IisConfig)?.A("sites") ?? []))
        {
            var missing = site.Strings("missingUsefulFields");
            if (site.B("loggingEnabled") != true || missing.Count == 0 || IisLoggingAdvice.ForSite(site.S("name") ?? "?", site.Strings("logFields"), missing) is not { } advice)
            {
                continue;
            }

            var bytes = missing.Any(m => m.Contains("bytes", StringComparison.OrdinalIgnoreCase));
            yield return new Finding(IisFieldsRule, Key(IisFieldsRule, site.S("name")), Severity.Low,
                advice.Title,
                advice.Impact,
                bytes
                    ? "Without these fields SysLense cannot measure web traffic or response times for this site, so sizing and the request findings are incomplete."
                    : "Without these fields SysLense cannot analyse this site fully.",
                $"Add {string.Join(", ", missing)} to the IIS log of {site.S("name")}.",
                ["IIS applies it at once and starts a new log file; nothing is lost."],
                advice.Script, "cmd");
        }
    }
}
