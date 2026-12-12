using System.Globalization;
using SysLense.Core.Formatting;

namespace SysLense.Core.HealthCheck;

/// <summary>
/// The server size needed (SPEC §6.3 section 5), from the measured period:
/// <list type="bullet">
/// <item>vCPU: enough that busy-time CPU (95th percentile) stays under ~65 % and sustained bursts fit; the upper value also fits the peak.</item>
/// <item>RAM: peak use plus 25 % headroom, counting SQL Server at what it needs (its data size) rather than all it took.</item>
/// <item>Disk: used plus a year of growth plus 25 % headroom.</item>
/// <item>Bandwidth: monthly transfer × 1.5.</item>
/// </list>
/// </summary>
public static class Sizing
{
    /// <summary>Busy-time CPU should stay under this share of the recommended vCPUs.</summary>
    public const double BusyTarget = 0.65;

    /// <summary>Sustained bursts may use this share.</summary>
    public const double BurstTarget = 0.95;

    /// <summary>The single busiest minute may use this share.</summary>
    public const double PeakTarget = 0.90;

    /// <summary>RAM and disk headroom.</summary>
    public const double Headroom = 1.25;

    private const double Gib = 1024.0 * 1024 * 1024;

    private static readonly int[] s_vcpus = [2, 4, 6, 8, 12, 16, 20, 24, 32, 48, 64, 96, 128];
    private static readonly int[] s_ramGb = [4, 8, 12, 16, 24, 32, 48, 64, 96, 128, 192, 256, 384, 512, 768, 1024, 1536, 2048];
    private static readonly int[] s_diskGb = [64, 128, 256, 512, 768, 1024, 1536, 2048, 3072, 4096, 6144, 8192, 12288, 16384, 24576, 32768];
    private static readonly int[] s_bandwidthGb = [10, 20, 50, 100, 200, 300, 500, 750, 1000, 1500, 2000, 3000, 5000, 10000, 20000, 50000];

    /// <summary>The four recommendations; each is null when its data is missing.</summary>
    public static SizingAdvice Advise(HealthContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        return new SizingAdvice(Cpu(ctx), Ram(ctx), Disk(ctx), Bandwidth(ctx));
    }

    private static SizingLine? Cpu(HealthContext ctx)
    {
        var cpus = ctx.Data(CheckKeys.Overview)?.P("host")?.N("logicalProcessors");
        var cpu = Metric(ctx, "CPU", "%");
        if (cpus is not > 0 || cpu is null)
        {
            return null;
        }

        double n = cpus.Value, busy = cpu.Value.P95, peak = cpu.Value.Peak;
        // The worst sustained burst: the highest average of a CPU period of 5 minutes or more.
        var burst = (ctx.Data(CheckKeys.SpikesCpu)?.A("periods") ?? [])
            .Where(p => p.N("minutes") >= 5).Select(p => p.N("avg") ?? 0).DefaultIfEmpty(busy).Max();
        var low = Round(s_vcpus, Math.Max(n * busy / 100 / BusyTarget, n * burst / 100 / BurstTarget));
        var high = Math.Max(low, Round(s_vcpus, n * peak / 100 / PeakTarget));
        var text = low == high ? $"{low} vCPU" : $"{low}–{high} vCPU";
        return new SizingLine(text,
            Inv($"Busy time (95th percentile) {busy:0}% of {n:0} = {n * busy / 100:0.#} vCPU busy; bursts reach {burst:0}% ({n * burst / 100:0.#} vCPU) and the peak {peak:0}% ({n * peak / 100:0.#} vCPU). ")
            + Inv($"{low} keeps busy time under {BusyTarget:P0} and fits the bursts") + (high > low ? Inv($"; {high} also fits the peak.") : "."));
    }

    private static SizingLine? Ram(HealthContext ctx)
    {
        var usedGb = Metric(ctx, "RAM used", "GB");
        var usedPct = Metric(ctx, "RAM used", "% of RAM");
        if (usedGb is null)
        {
            return null;
        }

        var ramGb = usedPct is { Peak: > 0 } p ? usedGb.Value.Peak * 100 / p.Peak : (double?)null;
        var data = ctx.Data(CheckKeys.Resources);
        var sqlHeldPeak = (data?.A("sqlServer") ?? []).Sum(s => s.P("memoryHeld")?.N("peak") ?? 0);
        var sqlHeldAvg = (data?.A("sqlServer") ?? []).Sum(s => s.P("memoryHeld")?.N("avg") ?? 0);
        if (sqlHeldPeak <= 0)
        {
            var need = usedGb.Value.Peak * Headroom;
            var size = Round(s_ramGb, need);
            return new SizingLine($"{size} GB RAM", Inv($"Peak use {usedGb.Value.Peak:0.#} GB + 25% headroom = {need:0.#} GB."));
        }

        // SQL Server takes whatever it may; what it needs is about its data (user data files) plus 20 % for plans and work memory.
        var dataGb = (ctx.Data(CheckKeys.SqlConfig)?.A("instances") ?? [])
            .SelectMany(i => i.A("databases")).Where(d => d.B("isSystem") != true)
            .SelectMany(d => d.A("files")).Where(f => f.S("type") == "ROWS").Sum(f => f.N("sizeMb") ?? 0) / 1024;
        var sqlNeed = dataGb > 0 ? Math.Min(sqlHeldPeak, dataGb * 1.2 + 1) : sqlHeldPeak;
        var others = Math.Max(0, usedGb.Value.Peak - sqlHeldPeak);
        var total = (others + sqlNeed) * Headroom;
        var recommended = Round(s_ramGb, total);
        var reason = Inv($"Peak use {usedGb.Value.Peak:0.#} GB") + (ramGb is { } r ? Inv($" of {r:0} GB") : string.Empty)
            + Inv($": SQL Server held {(sqlHeldPeak - sqlHeldAvg < 0.1 ? string.Empty : Inv($"{sqlHeldAvg:0.#}–"))}{sqlHeldPeak:0.#} GB, everything else up to {others:0.#} GB. ")
            + (dataGb > 0 && sqlNeed < sqlHeldPeak
                ? Inv($"SQL Server's real need is about {sqlNeed:0.#} GB (its {dataGb:0.#} GB of data + 20%), ")
                : Inv($"SQL Server needs what it holds ({sqlNeed:0.#} GB), "))
            + Inv($"so ({others:0.#} + {sqlNeed:0.#}) GB + 25% headroom = {total:0.#} GB.");
        return new SizingLine($"{recommended} GB RAM", reason);
    }

    private static SizingLine? Disk(HealthContext ctx)
    {
        var disks = (ctx.Data(CheckKeys.Resources)?.A("disks") ?? []).ToList();
        if (disks.Count == 0)
        {
            return null;
        }

        var used = disks.Sum(d => d.N("usedBytes") ?? 0) / Gib;
        var growthPerYear = disks.Sum(d => Math.Max(0, d.N("growthPerDayBytes") ?? 0)) * 365 / Gib;
        var need = (used + growthPerYear) * Headroom;
        var size = Round(s_diskGb, need);
        var sql = ctx.Data(CheckKeys.SqlConfig) is not null;
        return new SizingLine($"{Gb(size)} {(sql ? "SSD/NVMe" : "SSD")}",
            Inv($"{Gb(used)} used, growing about {Gb(growthPerYear)} a year: ({Gb(used)} + {Gb(growthPerYear)}) + 25% headroom = {Gb(need)}.")
            + (sql ? " SQL Server data and logs need low-latency storage." : string.Empty));
    }

    private static SizingLine? Bandwidth(HealthContext ctx)
    {
        if (ctx.Data(CheckKeys.Resources)?.P("transferred") is not { } t || t.N("networkPerMonthBytes") is not { } month || month <= 0)
        {
            return null;
        }

        var gb = month / Gib;
        var size = Round(s_bandwidthGb, gb * 1.5);
        var web = t.N("webPerMonthBytes") is { } w ? Inv($" ({w / Gib:0} GB of it web traffic)") : string.Empty;
        return new SizingLine(Inv($"{Gb(size)}+ a month"), Inv($"About {gb:0} GB a month moved{web} × 1.5 = {gb * 1.5:0} GB."));
    }

    /// <summary>The smallest standard size of at least <paramref name="need"/> (or the largest, or the need rounded up beyond it).</summary>
    private static int Round(int[] sizes, double need)
    {
        foreach (var s in sizes)
        {
            if (s >= need - 1e-9)
            {
                return s;
            }
        }

        return (int)Math.Ceiling(need);
    }

    private static (double Avg, double P95, double Peak)? Metric(HealthContext ctx, string name, string unit) =>
        (ctx.Data(CheckKeys.Resources)?.A("metrics") ?? []).Where(m => m.S("metric") == name && m.S("unit") == unit)
            .Select(m => ((double Avg, double P95, double Peak)?)(m.N("avg") ?? 0, m.N("p95") ?? 0, m.N("peak") ?? 0)).FirstOrDefault();

    /// <summary>"300 GB", "1.5 TB" (GB = 1024³ bytes, as everywhere in SysLense).</summary>
    private static string Gb(double gb) => gb >= 1024 ? Units.Number(Math.Round(gb / 1024, 2), "TB") : Units.Number(Math.Round(gb), "GB");

    private static string Inv(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
