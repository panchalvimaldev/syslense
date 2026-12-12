namespace SysLense.Core.HealthCheck;

/// <summary>Server rules: memory pressure, disks filling up, end of support.</summary>
public static partial class HealthRules
{
    /// <summary>Rule id: memory overcommitted / paging while SQL Server holds almost all RAM.</summary>
    public const string MemoryPressureRule = "memory-pressure";
    /// <summary>Rule id: a disk filling up.</summary>
    public const string DiskRule = "disk-filling";
    /// <summary>Rule id: Windows or SQL Server end of support near or past.</summary>
    public const string SupportRule = "end-of-support";

    private const double Gib = 1024.0 * 1024 * 1024;

    private static IEnumerable<Finding> MemoryPressure(HealthContext ctx)
    {
        if (ctx.Data(CheckKeys.Resources) is not { } data)
        {
            yield break;
        }

        var metrics = data.A("metrics").ToList();
        var committedPct = metrics.FirstOrNull(m => m.S("metric") == "Memory committed" && m.S("unit") == "% of RAM");
        var committedGb = metrics.FirstOrNull(m => m.S("metric") == "Memory committed" && m.S("unit") == "GB");
        var usedPct = metrics.FirstOrNull(m => m.S("metric") == "RAM used" && m.S("unit") == "% of RAM");
        var usedGb = metrics.FirstOrNull(m => m.S("metric") == "RAM used" && m.S("unit") == "GB");
        var over = committedPct?.N("peak") >= ctx.Settings.MemoryCommitPct;
        var full = usedPct?.N("p95") >= 95;
        if (!over && !full)
        {
            yield break;
        }

        var ramGb = usedPct?.N("peak") is > 0 && usedGb?.N("peak") is > 0 ? usedGb.Value.N("peak")!.Value * 100 / usedPct.Value.N("peak")!.Value : (double?)null;
        var sqlHeld = data.A("sqlServer").Sum(s => s.P("memoryHeld")?.N("avg") ?? 0);
        var sqlPeak = data.A("sqlServer").Sum(s => s.P("memoryHeld")?.N("peak") ?? 0);
        var sqlShare = ramGb is > 0 ? 100 * sqlPeak / ramGb.Value : 0;
        var sqlHog = sqlShare >= ctx.Settings.SqlMemorySharePct;
        var maxUnset = ctx.Data(CheckKeys.SqlMemory)?.A("instances").Any(i => i.B("maxServerMemorySet") == false) == true;

        var evidence = new List<string>();
        if (over)
        {
            evidence.Add(Inv($"Committed memory peaked at {N(committedGb?.N("peak") ?? 0, "GB")}, {Pct(committedPct!.Value.N("peak") ?? 0)} of RAM (average {Pct(committedPct.Value.N("avg") ?? 0)}): Windows had to use the page file."));
        }

        if (usedPct is { } u)
        {
            evidence.Add(Inv($"RAM used: average {Pct(u.N("avg") ?? 0)}, busy time (95th percentile) {Pct(u.N("p95") ?? 0)}, peak {Pct(u.N("peak") ?? 0)}") + (ramGb is { } r ? Inv($" of {N(r, "GB")}.") : "."));
        }

        if (sqlPeak > 0)
        {
            evidence.Add(Inv($"SQL Server held {N(sqlHeld, "GB")} on average and up to {N(sqlPeak, "GB")} ({sqlShare:0}% of RAM)."));
        }

        if (ctx.Data(CheckKeys.SpikesMemory)?.A("worstMinutes").FirstOrNull() is { } worst && worst.T("minuteUtc") is { } at)
        {
            evidence.Add(Inv($"Worst minute: {ctx.At(at)} at {Pct(worst.N("value") ?? 0)} of RAM used."));
        }

        var title = over && sqlHog ? "Memory is overcommitted while SQL Server holds almost all RAM"
            : over ? "Memory is overcommitted: Windows is using the page file"
            : sqlHog ? "RAM is nearly full, most of it held by SQL Server"
            : "RAM is nearly full";
        yield return new Finding(MemoryPressureRule, Key(MemoryPressureRule), Severity.High, title, evidence,
            "When committed memory exceeds physical RAM, Windows moves memory to the page file on disk; every process that touches it waits for the disk, so the whole server slows down, often for minutes at a time.",
            maxUnset && sqlHog
                ? "Cap SQL Server's memory (see the max server memory finding) so Windows and the other processes stop paging."
                : sqlHog
                    ? "Lower SQL Server's max server memory a little, or add RAM."
                    : "Find the processes using the most memory (sql_memory, Overview) and reduce them, or add RAM.",
            [
                "If memory is still short after capping SQL Server, the server needs more RAM: see the server size section.",
                "Scheduled tools that compress or copy large files (backups) also take a lot of memory while they run.",
            ]);
    }

    private static IEnumerable<Finding> DiskFilling(HealthContext ctx)
    {
        foreach (var disk in (ctx.Data(CheckKeys.Resources)?.A("disks") ?? []))
        {
            var total = disk.N("totalBytes") ?? 0;
            var used = disk.N("usedBytes") ?? 0;
            var growth = disk.N("growthPerDayBytes") ?? 0;
            if (total <= 0)
            {
                continue;
            }

            var free = Math.Max(0, total - used);
            var days = growth > 0 ? free / growth : (double?)null;
            var usedPct = 100 * used / total;
            Severity? severity = days <= ctx.Settings.DiskFullUrgentDays ? Severity.High
                : days <= ctx.Settings.DiskFullWarnDays ? Severity.Medium
                : usedPct >= 95 ? Severity.Medium
                : null;
            if (severity is null)
            {
                continue;
            }

            var volume = disk.S("volume") ?? "?";
            var evidence = new List<string> { Inv($"{volume}: {B(used)} of {B(total)} used ({usedPct:0.#}%), {B(free)} free.") };
            if (growth > 0)
            {
                evidence.Add(Inv($"It grew by {B(growth)} a day in this period: full in about {days:0} days ({ctx.At(ctx.NowUtc.AddDays(days!.Value)).Split(' ')[1]})."));
            }

            yield return new Finding(DiskRule, Key(DiskRule, volume), severity.Value,
                days is { } d ? Inv($"Disk {volume} will be full in about {d:0} days") : $"Disk {volume} is almost full",
                evidence,
                "When a volume is full, SQL Server cannot grow its files (transactions fail), IIS cannot write logs and backups fail.",
                $"Free space on {volume} or extend it before it fills up.",
                [
                    "Look for old backups, IIS log files and temporary files first.",
                    "If the growth is data, plan the larger disk now: see the server size section.",
                ]);
        }
    }

    private static IEnumerable<Finding> EndOfSupport(HealthContext ctx)
    {
        foreach (var product in (ctx.Data(CheckKeys.EndOfSupport)?.A("products") ?? []))
        {
            var state = product.S("state");
            if (state is not ("Ended" or "EndingSoon"))
            {
                continue;
            }

            var dates = product.P("dates");
            var name = dates?.S("product") ?? product.S("installed") ?? "?";
            var end = dates?.S("extendedEnd") ?? "?";
            yield return new Finding(SupportRule, Key(SupportRule, name), state == "Ended" ? Severity.High : Severity.Medium,
                state == "Ended" ? $"{name} is out of support since {end}" : $"{name} support ends on {end}",
                [
                    $"Installed: {product.S("installed")}.",
                    state == "Ended" ? $"Extended support ended on {end}: no more security updates." : Inv($"Extended support ends in {product.L("daysToExtendedEnd")} days ({end})."),
                ],
                "After the end of extended support Microsoft publishes no more security updates, so known vulnerabilities stay open.",
                $"Plan the upgrade of {name} (or buy Extended Security Updates where available).",
                ["The support dates come from a table shipped with SysLense; check Microsoft's lifecycle page for the latest dates."]);
        }
    }

    /// <summary>The first item matching, or null.</summary>
    private static System.Text.Json.JsonElement? FirstOrNull(this IEnumerable<System.Text.Json.JsonElement> items, Func<System.Text.Json.JsonElement, bool>? match = null) =>
        items.Where(i => match is null || match(i)).Select(i => (System.Text.Json.JsonElement?)i).FirstOrDefault();
}
