using System.Globalization;
using SysLense.Core.Formatting;

namespace SysLense.Core.HealthCheck;

/// <summary>Builds a <see cref="HealthReport"/> (SPEC §6.3) from the context, the findings and the server notes.</summary>
public static class ReportBuilder
{
    /// <summary>Most check notes listed under coverage.</summary>
    private const int MaxNotes = 20;

    /// <summary>
    /// The report. Findings whose key has a server note are moved to <see cref="HealthReport.Ignored"/> with the note
    /// (SPEC §6.5).
    /// </summary>
    public static HealthReport Build(string id, string trigger, HealthContext ctx, IReadOnlyList<Finding> findings, IReadOnlyCollection<ServerNote> notes,
        IReadOnlyList<NamedEntity> names, IReadOnlyList<string>? problems = null)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(findings);
        ArgumentNullException.ThrowIfNull(notes);
        var byKey = notes.GroupBy(n => n.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var shown = findings.Where(f => !byKey.ContainsKey(f.Key)).ToList();
        var ignored = findings.Where(f => byKey.ContainsKey(f.Key)).Select(f => new IgnoredFinding(f, byKey[f.Key].Note)).ToList();
        var zoneId = ctx.Zone.Id;
        return new HealthReport(id, ctx.NowUtc, ctx.FromUtc, ctx.ToUtc, trigger, zoneId, Server(ctx), Summary(shown), Resources(ctx),
            [.. ctx.Moments.Select(m => Moments.ToReport(m, ctx))], shown, ignored, Sizing.Advise(ctx), Coverage(ctx, problems ?? []), names, Top(ctx));
    }

    /// <summary>The 5 URLs using the most server time and the 5 queries with the most total duration.</summary>
    private static TopActivity? Top(HealthContext ctx)
    {
        var urls = (ctx.Data(CheckKeys.IisRequests)?.A("topUrls") ?? []).Take(5).Select(u => u.N("totalSeconds") is { } secs
            ? FormattableString.Invariant($"{u.S("method")} {u.S("url")} ({u.S("site")}): {Units.Count(u.L("requests") ?? 0)} requests, {Units.Duration(TimeSpan.FromSeconds(secs))} of server time, average {Units.Milliseconds(u.N("avgMs") ?? 0)}, slowest {Units.Milliseconds(u.N("maxMs") ?? 0)}")
            : FormattableString.Invariant($"{u.S("method")} {u.S("url")} ({u.S("site")}): {Units.Count(u.L("requests") ?? 0)} requests")).ToList();
        var queries = (ctx.Data(CheckKeys.SqlTopDuration)?.A("instances") ?? [])
            .SelectMany(i => i.A("queries"))
            .GroupBy(q => (q.S("database"), q.S("queryHash") ?? q.S("text")))
            .Select(g => g.OrderByDescending(q => q.N("durationMs")).First())
            .OrderByDescending(q => q.N("durationMs")).Take(5)
            .Select(q => FormattableString.Invariant($"{q.S("database") ?? "?"}: {Units.Count(q.L("executions") ?? 0)} runs, {Units.Milliseconds(q.N("durationMs") ?? 0)} in total, average {Units.Milliseconds(q.N("avgDurationMs") ?? 0)}: {Clip(q.S("text"))}"))
            .ToList();
        return urls.Count + queries.Count == 0 ? null : new TopActivity(urls, queries);
    }

    private static string Clip(string? text)
    {
        var line = string.Join(' ', (text ?? "?").Split((char[])['\r', '\n', '\t', ' '], StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= 200 ? line : line[..200] + "…";
    }

    /// <summary>Section 1: the state and the top 3 things to do.</summary>
    public static ReportSummary Summary(IReadOnlyList<Finding> findings)
    {
        ArgumentNullException.ThrowIfNull(findings);
        int high = findings.Count(f => f.Severity == Severity.High), medium = findings.Count(f => f.Severity == Severity.Medium), low = findings.Count(f => f.Severity == Severity.Low);
        var state = high > 0 ? OverallState.NeedsAttention : medium > 0 ? OverallState.WorthALook : OverallState.Healthy;
        var headline = state switch
        {
            OverallState.NeedsAttention => $"{Count(high, "high")}, {Count(medium, "medium")} and {Count(low, "low")}-importance finding{(high + medium + low == 1 ? "" : "s")}.",
            OverallState.WorthALook => $"{Count(medium, "medium")} and {Count(low, "low")}-importance finding{(medium + low == 1 ? "" : "s")}; nothing urgent.",
            _ => low > 0 ? $"Nothing needs attention; {Count(low, "low")}-importance finding{(low == 1 ? "" : "s")} worth knowing." : "Nothing needs attention in this period.",
        };
        var top = findings.Where(f => f.Severity != Severity.Low).Take(3).Select(f => f.Action).ToList();
        return new ReportSummary(state, headline, top, high, medium, low);

        static string Count(int n, string word) => n.ToString(CultureInfo.InvariantCulture) + " " + word;
    }

    private static ServerFacts Server(HealthContext ctx)
    {
        var overview = ctx.Data(CheckKeys.Overview);
        var host = overview?.P("host");
        var sql = (overview?.A("sqlServer") ?? [])
            .Select(s => $"{s.S("instance")}: SQL Server {s.S("version")} {s.S("edition")}".Trim()).ToList();
        var sites = (overview?.P("iis")?.A("sites") ?? []).Select(s => s.S("name")).OfType<string>().ToList();
        var os = host?.S("os") is { } o ? $"{o} (build {host?.S("osBuild")})" : null;
        return new ServerFacts(host?.S("machineName") ?? "this server", os, (int?)host?.L("logicalProcessors"), host?.L("ramBytes"), sql, sites,
            ctx.Hours + " (" + ctx.Zone.Id + ")");
    }

    private static ResourceUsage Resources(HealthContext ctx)
    {
        var data = ctx.Data(CheckKeys.Resources);
        var rows = new List<UsageRow>();
        foreach (var m in data?.A("metrics") ?? [])
        {
            var name = m.S("metric") ?? "?";
            var unit = m.S("unit") ?? string.Empty;
            rows.Add(new UsageRow(name, unit, m.N("avg") ?? 0, m.N("p95") ?? 0, m.N("peak") ?? 0));
        }

        foreach (var s in data?.A("sqlServer") ?? [])
        {
            if (s.P("memoryHeld") is { } held && held.N("minutes") > 0)
            {
                rows.Add(new UsageRow($"SQL Server memory held ({s.S("instance")})", "GB", held.N("avg") ?? 0, held.N("p95") ?? 0, held.N("peak") ?? 0));
            }

            if (s.P("pageLife") is { } ple && ple.N("minutes") > 0)
            {
                rows.Add(new UsageRow($"Page life expectancy ({s.S("instance")}), lowest {Units.Number(s.N("pageLifeLowest") ?? ple.N("min") ?? 0)} s", "s",
                    ple.N("avg") ?? 0, ple.N("p95") ?? 0, ple.N("peak") ?? 0));
            }
        }

        TransferPerMonth? transfer = null;
        if (data?.P("transferred") is { } t && t.N("networkPerMonthBytes") is { } total)
        {
            var web = t.N("webPerMonthBytes");
            transfer = new TransferPerMonth((long)total, web is { } w ? (long)w : null, web is { } w2 ? (long)Math.Max(0, total - w2) : null,
                (t.N("webRequestsWithoutBytes") ?? 0) > 0);
        }

        var disks = (data?.A("disks") ?? []).Select(d =>
        {
            double totalBytes = d.N("totalBytes") ?? 0, used = d.N("usedBytes") ?? 0, growth = d.N("growthPerDayBytes") ?? 0;
            return new DiskUsage(d.S("volume") ?? "?", (long)totalBytes, (long)used, d.N("usedPct") ?? 0, d.L("growthPerDayBytes"),
                growth > 0 ? Math.Round(Math.Max(0, totalBytes - used) / growth) : null);
        }).ToList();
        return new ResourceUsage(rows, transfer, disks, ctx.Charts);
    }

    private static Coverage Coverage(HealthContext ctx, IReadOnlyList<string> problems)
    {
        var collected = ctx.Data(CheckKeys.Overview)?.P("collected");
        var gaps = (collected?.A("gaps") ?? []).Take(5)
            .Select(g => $"{ctx.Span(g.T("fromUtc") ?? ctx.FromUtc, g.T("toUtc") ?? ctx.FromUtc)} ({Units.Duration(TimeSpan.FromMinutes(g.N("minutes") ?? 0))})").ToList();
        var sources = ctx.Checks.OrderBy(c => c.Key, StringComparer.Ordinal)
            .Select(c => new SourceStatus(c.Key, c.Value.Available, c.Value.Available ? c.Value.Summary : c.Value.Reason ?? c.Value.Summary)).ToList();
        var notes = problems.Concat(ctx.Checks.Values.Where(c => c.Available).SelectMany(c => c.Notes))
            .Where(n => !n.StartsWith("Window shortened", StringComparison.Ordinal)).Distinct(StringComparer.Ordinal).Take(MaxNotes).ToList();
        return new Coverage(collected?.T("fromUtc"), collected?.T("toUtc"), gaps, sources, notes);
    }
}
