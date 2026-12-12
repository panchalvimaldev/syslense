namespace SysLense.Core.HealthCheck;

/// <summary>Job rules: failing jobs, short job history, heavy jobs overlapping each other or business hours.</summary>
public static partial class HealthRules
{
    /// <summary>Rule id: failing SQL Agent jobs.</summary>
    public const string JobFailingRule = "sql-job-failing";
    /// <summary>Rule id: SQL Agent job history too short.</summary>
    public const string JobHistoryRule = "sql-job-history-short";
    /// <summary>Rule id: heavy jobs overlapping each other.</summary>
    public const string JobOverlapRule = "job-overlap";
    /// <summary>Rule id: heavy jobs running into business hours.</summary>
    public const string BusinessHoursJobRule = "job-business-hours";

    private static IEnumerable<Finding> FailingJobs(HealthContext ctx)
    {
        foreach (var inst in (ctx.Data(CheckKeys.SqlJobs)?.A("instances") ?? []))
        {
            var catalog = inst.A("jobs").ToDictionary(j => j.S("name") ?? string.Empty, StringComparer.Ordinal);
            foreach (var job in inst.A("runs").Where(r => r.N("failures") > 0))
            {
                var name = job.S("job") ?? "?";
                long runs = job.L("runs") ?? 0, failures = job.L("failures") ?? 0;
                var lastFailure = inst.A("failures").Where(f => f.S("job") == name).OrderByDescending(f => f.T("startUtc")).FirstOrNull();
                var evidence = new List<string> { Inv($"{C(failures)} of {Plural(runs, "run", "runs")} failed in the period; the last run {(job.S("lastStatus") == "Succeeded" ? "succeeded" : "failed")} ({ctx.At(job.T("lastStartUtc") ?? ctx.ToUtc)}).") };
                if (lastFailure is { } f)
                {
                    evidence.Add($"Last failure: {ctx.At(f.T("startUtc") ?? ctx.ToUtc)}, step {f.S("step")}: {Clip(f.S("message"), 200)}");
                }

                if (catalog.TryGetValue(name, out var info) && info.B("notifyEmailOnFailure") == false)
                {
                    evidence.Add("Nobody is notified when it fails (no e-mail notification on failure).");
                }

                yield return new Finding(JobFailingRule, Key(JobFailingRule, inst.S("instance"), name), Severity.High,
                    failures == runs ? $"SQL Agent job \"{name}\" fails every time it runs" : $"SQL Agent job \"{name}\" failed {C(failures)} of {Plural(runs, "run", "runs")}",
                    evidence,
                    "A failing job means its work (backups, maintenance, data loads) is not done, and often nobody notices.",
                    $"Read the error of the last run of \"{name}\" and fix its cause; add a failure notification.",
                    ["SQL Server Management Studio: SQL Server Agent → Jobs → the job → View History shows each step's message."]);
            }
        }
    }

    private static IEnumerable<Finding> ShortJobHistory(HealthContext ctx)
    {
        foreach (var inst in (ctx.Data(CheckKeys.SqlJobs)?.A("instances") ?? []))
        {
            if (inst.P("history") is not { } history || history.T("oldestHistoryUtc") is not { } oldest || !inst.A("jobs").Any())
            {
                continue;
            }

            var days = (ctx.NowUtc - oldest).TotalDays;
            if (days >= ctx.Settings.JobHistoryMinDays)
            {
                continue;
            }

            yield return new Finding(JobHistoryRule, Key(JobHistoryRule, inst.S("instance")), Severity.Low,
                $"SQL Agent keeps only {DaysText(days)} of job history on {inst.S("instance")}",
                [Inv($"The oldest entry in msdb is from {ctx.At(oldest)} ({C(history.L("historyRows") ?? 0)} rows).")],
                "SQL Agent trims its history by row count (1,000 rows in total and 100 per job by default); on a server with many jobs that is only a few days, so last week's failures and run times are already gone when someone looks.",
                $"Raise the job history limits on {inst.S("instance")}.",
                ["SysLense keeps its own copy of the history it has collected, but other tools and people read msdb."],
                """
                -- Review first. Keeps more SQL Agent job history in msdb (a few MB).
                EXEC msdb.dbo.sp_set_sqlagent_properties @jobhistory_max_rows = 50000, @jobhistory_max_rows_per_job = 1000;
                """, "sql");
        }
    }

    private static IEnumerable<Finding> OverlappingJobs(HealthContext ctx)
    {
        foreach (var inst in (ctx.Data(CheckKeys.SqlJobs)?.A("instances") ?? []))
        {
            var heavy = inst.A("runTimes").Where(r => r.N("minutes") >= ctx.Settings.HeavyJobMinutes).Select(r => (Job: r.S("job"), Start: r.T("startUtc"))).ToHashSet();
            var pairs = inst.A("overlaps")
                .Where(o => o.N("overlapMinutes") >= 5 && heavy.Contains((o.S("first"), o.T("firstStartUtc"))) && heavy.Contains((o.S("second"), o.T("secondStartUtc"))))
                .GroupBy(o => string.CompareOrdinal(o.S("first"), o.S("second")) <= 0 ? (o.S("first"), o.S("second")) : (o.S("second"), o.S("first")))
                .OrderByDescending(g => g.Sum(o => o.N("overlapMinutes") ?? 0)).Take(3);
            foreach (var g in pairs)
            {
                var (a, b) = g.Key;
                yield return new Finding(JobOverlapRule, Key(JobOverlapRule, inst.S("instance"), a, b), Severity.Medium,
                    $"Heavy jobs \"{a}\" and \"{b}\" run at the same time",
                    [.. g.OrderByDescending(o => o.T("firstStartUtc")).Take(4).Select(o => Inv($"{ctx.At(o.T("secondStartUtc") ?? ctx.ToUtc)}: overlapped for {N(o.N("overlapMinutes") ?? 0)} min."))
                        .Prepend(Inv($"They overlapped {Plural(g.Count(), "time", "times")} in the period."))],
                    "Heavy jobs running together compete for disk, CPU and memory, so both take longer and may run into business hours.",
                    $"Move \"{a}\" or \"{b}\" so they no longer overlap.",
                    ["Index maintenance, full backups and integrity checks each read most of the database: run them one after another."]);
            }
        }
    }

    private static IEnumerable<Finding> JobsInBusinessHours(HealthContext ctx)
    {
        var runs = new List<(string Job, string Label, DateTime From, DateTime To)>();
        foreach (var inst in (ctx.Data(CheckKeys.SqlJobs)?.A("instances") ?? []))
        {
            runs.AddRange(inst.A("runTimes").Where(r => r.N("minutes") >= ctx.Settings.HeavyJobMinutes && r.T("startUtc") is not null && r.T("endUtc") is not null)
                .Select(r => (r.S("job") ?? "?", $"SQL Agent job \"{r.S("job")}\"", r.T("startUtc")!.Value, r.T("endUtc")!.Value)));
        }

        foreach (var (key, output) in ctx.Checks.Where(c => c.Key.StartsWith(CheckKeys.CustomLogs + ":", StringComparison.Ordinal) && c.Value.Available))
        {
            var source = output.Data.S("source") ?? key[(CheckKeys.CustomLogs.Length + 1)..];
            foreach (var job in output.Data.A("jobs"))
            {
                runs.AddRange(job.A("recent").Where(r => r.N("minutes") >= ctx.Settings.HeavyJobMinutes && r.T("startUtc") is not null && r.T("endUtc") is not null)
                    .Select(r => ($"{source}: {job.S("job")}", $"{source} ({job.S("job")}, from its log)", r.T("startUtc")!.Value, r.T("endUtc")!.Value)));
            }
        }

        foreach (var g in runs.GroupBy(r => r.Job))
        {
            var all = g.ToList();
            var into = all.Where(r => ctx.BusinessOverlap(r.From, r.To) >= TimeSpan.FromMinutes(5)).OrderByDescending(r => r.From).ToList();
            if (into.Count == 0 || (into.Count < 2 && ctx.Days > 2))
            {
                continue;
            }

            var label = all[0].Label;
            var evidence = new List<string>
            {
                Inv($"{into.Count} of {Plural(all.Count, "run", "runs")} ran into business hours ({ctx.Hours}); for example {List(into.Take(3).Select(r => ctx.Span(r.From, r.To)))}."),
            };
            if (MemoryWhile(ctx, into) is { } memory)
            {
                evidence.Add(memory);
            }

            var drops = ctx.Moments.Where(m => m.Window.Kind == MomentKinds.PageLifeDrop && all.Any(r => r.From <= m.Window.FromUtc && r.To >= m.Window.FromUtc)).ToList();
            if (drops.Count > 0)
            {
                evidence.Add($"SQL Server page life collapsed while it ran: {List(drops.Take(3).Select(m => ctx.At(m.Window.FromUtc)))}.");
            }

            yield return new Finding(BusinessHoursJobRule, Key(BusinessHoursJobRule, g.Key), Severity.Medium,
                $"{label} runs into business hours",
                evidence,
                "A heavy job that is still running when people start work competes with them for CPU, memory and disk, so the first hours of the day are slow.",
                $"Start {label} earlier or make it shorter, so it ends before {ctx.Hours.Start:HH:mm}.",
                ["If it cannot move, give it fewer resources (lower compression level, fewer parallel streams, a smaller batch)."]);
        }
    }

    /// <summary>"RAM used averaged X% while it ran, Y% otherwise", from the hourly RAM chart, when the difference is 10 points or more.</summary>
    private static string? MemoryWhile(HealthContext ctx, IReadOnlyList<(string Job, string Label, DateTime From, DateTime To)> runs)
    {
        if (ctx.Chart(ChartTitles.RamUsed) is not { Points.Count: > 0 } chart)
        {
            return null;
        }

        var during = chart.Points.Where(p => runs.Any(r => p.TimeUtc.AddHours(1) > r.From && p.TimeUtc < r.To)).ToList();
        var outside = chart.Points.Except(during).ToList();
        if (during.Count == 0 || outside.Count == 0)
        {
            return null;
        }

        double inside = during.Average(p => p.Avg), other = outside.Average(p => p.Avg), peak = during.Max(p => p.Max);
        return inside - other >= 10 || peak >= 95
            ? Inv($"RAM used averaged {Pct(inside)} while it ran (peak {Pct(peak)}), against {Pct(other)} the rest of the time.")
            : null;
    }
}
