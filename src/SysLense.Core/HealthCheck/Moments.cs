using System.Globalization;
using SysLense.Core.Formatting;

namespace SysLense.Core.HealthCheck;

/// <summary>Titles of the hourly resource charts in <see cref="HealthContext.Charts"/> and the report.</summary>
public static class ChartTitles
{
    /// <summary>CPU, % of all cores.</summary>
    public const string Cpu = "CPU";
    /// <summary>RAM used, % of physical RAM.</summary>
    public const string RamUsed = "RAM used";
    /// <summary>Disk latency, worse of read and write, ms.</summary>
    public const string DiskLatency = "Disk latency";
    /// <summary>Network in + out, Mbps.</summary>
    public const string Network = "Network";
    /// <summary>SQL Server page life expectancy, s.</summary>
    public const string PageLife = "SQL Server page life";
}

/// <summary>
/// The worst moments (SPEC §6.3 section 3): picks the windows to look at from the stage-1 spikes, and turns what the
/// stage-2 checks found in each into a ranked "what was running" list.
/// </summary>
public static class Moments
{
    /// <summary>Most moments in a report.</summary>
    public const int MaxMoments = 6;

    /// <summary>Most moments of one kind.</summary>
    private const int MaxPerKind = 3;

    /// <summary>The windows to look at more closely, worst first: CPU bursts, page life collapses, memory and disk latency periods.</summary>
    public static IReadOnlyList<MomentWindow> Pick(HealthContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var s = ctx.Settings;
        var list = new List<MomentWindow>();
        foreach (var p in Periods(ctx, CheckKeys.SpikesCpu, s.CpuBurstMinutes))
        {
            var business = ctx.BusinessOverlap(p.From, p.To) > TimeSpan.Zero;
            list.Add(new MomentWindow(MomentKinds.CpuBurst, p.From, p.To, business ? "CPU burst in business hours" : "CPU burst",
                Inv($"CPU averaged {Units.Number(p.Avg, "%")} (peak {Units.Number(p.Peak, "%")}) for {p.Minutes} min."), 0, "cpu", null,
                p.Avg * p.Minutes * (business ? 2 : 1)));
        }

        foreach (var inst in (ctx.Data(CheckKeys.SpikesPle)?.A("instances") ?? []))
        {
            foreach (var d in inst.A("drops").Where(d => d.N("dropPct") >= s.PageLifeDropPct && d.T("minuteUtc") is not null))
            {
                var at = d.T("minuteUtc")!.Value;
                list.Add(new MomentWindow(MomentKinds.PageLifeDrop, at, at.AddMinutes(1), "SQL Server page life collapsed",
                    Inv($"Page life on {inst.S("instance")} fell from {Units.Number(d.N("before") ?? 0)} s to {Units.Number(d.N("after") ?? 0)} s ({d.N("dropPct"):0}% drop)."),
                    30, "ple", inst.S("instance"), (d.N("dropPct") ?? 0) * 20));
            }
        }

        foreach (var p in Periods(ctx, CheckKeys.SpikesMemory, 5))
        {
            list.Add(new MomentWindow(MomentKinds.MemoryPressure, p.From, p.To, "RAM nearly full",
                Inv($"RAM used averaged {Units.Number(p.Avg, "%")} (peak {Units.Number(p.Peak, "%")}) for {p.Minutes} min."), 15, "memory", null,
                p.Avg * p.Minutes / 2));
        }

        foreach (var p in Periods(ctx, CheckKeys.SpikesDisk, 3))
        {
            list.Add(new MomentWindow(MomentKinds.DiskLatency, p.From, p.To, "Slow disk",
                Inv($"Disk latency averaged {Units.Number(p.Avg, "ms")} (peak {Units.Number(p.Peak, "ms")}) for {p.Minutes} min."), 15, "disk_latency", null,
                p.Peak * p.Minutes / 10));
        }

        return [.. list.GroupBy(m => m.Kind).SelectMany(g => g.OrderByDescending(m => m.Score).Take(MaxPerKind))
            .OrderByDescending(m => m.Score).Take(MaxMoments).OrderBy(m => m.FromUtc)];
    }

    /// <summary>What was running in a moment, ranked: the likeliest causes first.</summary>
    public static IReadOnlyList<RunningItem> Running(MomentData moment, HealthContext ctx)
    {
        ArgumentNullException.ThrowIfNull(moment);
        ArgumentNullException.ThrowIfNull(ctx);
        var w = moment.Window;
        var web = new List<RunningItem>();
        var sql = new List<RunningItem>();
        var jobs = new List<RunningItem>();
        var checks = moment.Checks;

        if (Data(checks, CheckKeys.IisRequests) is { } iis)
        {
            var storms = iis.A("storms").ToList();
            foreach (var s in storms.Take(2))
            {
                double first = s.N("firstAvgMs") ?? 0, last = s.N("lastAvgMs") ?? 0;
                web.Add(new RunningItem("web", Inv($"{s.S("client")} called {s.S("url")} {Units.Count(s.L("calls") ?? 0)} times ({Units.Number(s.N("perMinute") ?? 0)} a minute)")
                    + (first > 0 && last >= 2 * first ? $", response times rising from {Units.Milliseconds(first)} to {Units.Milliseconds(last)} (max {Units.Milliseconds(s.N("maxMs") ?? last)})" : string.Empty)));
            }

            var stormUrls = storms.Select(s => s.S("url")).ToHashSet(StringComparer.Ordinal);
            foreach (var u in iis.A("topUrls").Where(u => !stormUrls.Contains(u.S("url"))).Take(2))
            {
                web.Add(new RunningItem("web", u.N("totalSeconds") is { } secs
                    ? Inv($"{u.S("method")} {u.S("url")}: {Units.Count(u.L("requests") ?? 0)} requests, {Units.Duration(TimeSpan.FromSeconds(secs))} of server time (average {Units.Milliseconds(u.N("avgMs") ?? 0)})")
                    : Inv($"{u.S("method")} {u.S("url")}: {Units.Count(u.L("requests") ?? 0)} requests")));
            }

            if (storms.Count == 0 && iis.A("topClients").FirstOrDefault() is { ValueKind: System.Text.Json.JsonValueKind.Object } c)
            {
                web.Add(new RunningItem("web", Inv($"Busiest client {c.S("client")}: {Units.Count(c.L("requests") ?? 0)} requests")));
            }
        }

        if (Data(checks, CheckKeys.SqlRunning) is { } running)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var r in running.A("instances").SelectMany(i => i.A("longest")).OrderByDescending(r => r.N("elapsedMs")))
            {
                var text = Clip(r.S("statement") ?? r.S("objectName") ?? r.S("command"), 90);
                if (!seen.Add(text) || seen.Count > 3)
                {
                    continue;
                }

                sql.Add(new RunningItem("sql", Inv($"SQL in {r.S("database") ?? "?"} running {Units.Milliseconds(r.N("elapsedMs") ?? 0)}")
                    + (r.S("waitType") is { } wait ? $" (waiting on {wait})" : string.Empty) + $": {text}"));
            }
        }

        if (Data(checks, CheckKeys.SqlTopCpu) is { } top && top.A("instances").SelectMany(i => i.A("queries")).FirstOrDefault() is { ValueKind: System.Text.Json.JsonValueKind.Object } q)
        {
            sql.Add(new RunningItem("sql", Inv($"Top query by CPU in {q.S("database") ?? "?"} ({Units.Milliseconds(q.N("cpuMs") ?? 0)} CPU over {Units.Count(q.L("executions") ?? 0)} runs): {Clip(q.S("text"), 90)}")));
        }

        if (Data(checks, CheckKeys.SqlJobs) is { } sqlJobs)
        {
            foreach (var r in sqlJobs.A("instances").SelectMany(i => i.A("runTimes")).Where(r => Overlaps(r, w)).OrderBy(r => r.T("startUtc")).Take(3))
            {
                jobs.Add(new RunningItem("job", $"SQL Agent job \"{r.S("job")}\" ({ctx.Span(r.T("startUtc")!.Value, r.T("endUtc")!.Value)})"));
            }
        }

        foreach (var (key, output) in checks.Where(c => c.Key.StartsWith(CheckKeys.CustomLogs + ":", StringComparison.Ordinal) && c.Value.Available))
        {
            var source = output.Data.S("source") ?? key[(CheckKeys.CustomLogs.Length + 1)..];
            foreach (var job in output.Data.A("jobs"))
            {
                foreach (var r in job.A("recent").Where(r => Overlaps(r, w)).Take(1))
                {
                    var end = r.T("endUtc");
                    jobs.Add(new RunningItem("log", $"{source}: {job.S("job")} ("
                        + (end is { } e ? ctx.Span(r.T("startUtc")!.Value, e) : $"since {ctx.At(r.T("startUtc")!.Value)}, still running") + ")"));
                }
            }
        }

        // Page life and memory: jobs and queries that read a lot come first; CPU and disk: web traffic first.
        IEnumerable<RunningItem> ordered = w.Kind is MomentKinds.PageLifeDrop or MomentKinds.MemoryPressure
            ? jobs.Concat(sql).Concat(web)
            : web.Concat(sql).Concat(jobs);
        return [.. ordered.Take(7)];
    }

    /// <summary>A moment as the report shows it.</summary>
    public static WorstMoment ToReport(MomentData moment, HealthContext ctx)
    {
        ArgumentNullException.ThrowIfNull(moment);
        var w = moment.Window;
        return new WorstMoment(w.Kind, w.FromUtc, w.ToUtc, w.Title, w.WhatHappened, Running(moment, ctx), moment.Chart);
    }

    private static bool Overlaps(System.Text.Json.JsonElement run, MomentWindow w) =>
        run.T("startUtc") is { } start && start < w.ToUtc && (run.T("endUtc") ?? DateTime.MaxValue) > w.LookFromUtc;

    private static System.Text.Json.JsonElement? Data(IReadOnlyDictionary<string, CheckOutput> checks, string key) =>
        checks.TryGetValue(key, out var c) && c.Available && c.Data.ValueKind == System.Text.Json.JsonValueKind.Object ? c.Data : null;

    private static IEnumerable<(DateTime From, DateTime To, int Minutes, double Avg, double Peak)> Periods(HealthContext ctx, string key, int minMinutes) =>
        (ctx.Data(key)?.A("periods") ?? [])
            .Where(p => p.N("minutes") >= minMinutes && p.T("fromUtc") is not null && p.T("toUtc") is not null)
            .Select(p => (p.T("fromUtc")!.Value, p.T("toUtc")!.Value, (int)(p.N("minutes") ?? 0), p.N("avg") ?? 0, p.N("peak") ?? 0));

    private static string Clip(string? text, int max)
    {
        var line = string.Join(' ', (text ?? "?").Split((char[])['\r', '\n', '\t', ' '], StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= max ? line : line[..max] + "…";
    }

    private static string Inv(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
