using System.Globalization;
using System.Text.Json;
using SysLense.Contracts;
using SysLense.Contracts.Api;
using SysLense.Core.Formatting;
using SysLense.Core.Timeline;
using SysLense.Core.Toolbox;

namespace SysLense.Server.Toolbox;

/// <summary>Average, 95th percentile, peak and minimum of one metric over the minutes with data.</summary>
internal sealed record MetricStats(string Metric, string Unit, double Avg, double P95, double Peak, double Min, int Minutes);

/// <summary><c>server_overview</c>: the machine, its SQL Server and IIS, and what has been collected.</summary>
internal sealed class ServerOverviewCheck(ToolboxContext context) : StoreCheck(context)
{
    public override string Name => "server_overview";

    public override string Description => "OS, CPU, RAM, uptime, SQL Server edition/version, IIS sites, and the data collected (period, gaps, sources).";

    public override IReadOnlyList<CheckParameter> Parameters => [];

    public override async Task<CheckResult> RunAsync(CheckRequest request, CancellationToken cancellationToken)
    {
        var store = Context.Store;
        var id = Context.AgentId;
        var host = await Context.HostAsync(cancellationToken).ConfigureAwait(false);
        var extent = await store.GetMetricExtentAsync(id, cancellationToken).ConfigureAwait(false);
        if (host is null && extent is null)
        {
            return Unavailable("No data has been collected yet: the Agent has not sent anything.");
        }

        var sql = new List<object>();
        foreach (var instance in await Context.SqlInstancesAsync(cancellationToken).ConfigureAwait(false))
        {
            var c = await Context.SqlConfigAsync(instance, cancellationToken).ConfigureAwait(false);
            sql.Add(new { Instance = instance, c?.Edition, c?.Version, c?.ProductLevel, c?.ProductUpdateLevel, c?.CpuCount, StartedUtc = c?.StartTimeUtc,
                Databases = c?.Databases.Count });
        }

        var iis = await store.GetLatestIisSitesAsync(id, cancellationToken).ConfigureAwait(false);
        var state = await store.GetAgentStateAsync(id, cancellationToken).ConfigureAwait(false);
        var health = ParseHealth(state?.HealthJson);

        IReadOnlyList<DataGap> gaps = [];
        TimeRange? period = null;
        if (extent is { } e)
        {
            var from = e.To - e.From > CheckLimits.MaxWindow ? e.To - CheckLimits.MaxWindow : e.From;
            period = new TimeRange(from, e.To.AddMinutes(1));
            var minutes = await store.ReadAsync("""
                SELECT DISTINCT minute_utc FROM metrics WHERE agent_id = $id AND metric = $m AND minute_utc >= $from ORDER BY 1;
                """, r => r.Utc(0), cancellationToken, ("id", id), ("m", MetricNames.CpuTotalPct), ("from", from)).ConfigureAwait(false);
            gaps = Coverage.Gaps(minutes, period.Value, TimeSpan.FromMinutes(10));
        }

        var notes = new List<string>();
        if (gaps.Count > 0)
        {
            notes.Add(string.Create(CultureInfo.InvariantCulture,
                $"{gaps.Count} gap(s) of 10 minutes or more in the collected data, {Units.Duration(TimeSpan.FromTicks(gaps.Sum(g => g.Duration.Ticks)))} in total."));
        }

        if (health?.Collectors.Where(c => c.Status is CollectorStatus.Degraded or CollectorStatus.Failed).ToList() is { Count: > 0 } bad)
        {
            notes.Add("Collectors not healthy: " + string.Join(", ", bad.Select(c => $"{c.Name} ({c.Status})")) + ".");
        }

        var data = new
        {
            Host = host is null ? null : new
            {
                host.MachineName, Os = host.OsProductName, host.OsVersion, host.OsBuild, host.OsDisplayVersion, Cpu = host.CpuModel,
                host.LogicalProcessors, RamBytes = host.TotalPhysicalMemoryBytes, host.LastBootUtc,
                Uptime = Units.Duration(TimeSpan.FromSeconds(host.UptimeSeconds)), host.TimeZoneId, host.AgentVersion, SnapshotUtc = host.TimestampUtc,
            },
            SqlServer = sql,
            Iis = iis is null ? null : new
            {
                iis.IisInstalled, iis.Problem, Sites = iis.Sites.Select(s => new { s.SiteId, s.Name, s.LoggingEnabled, s.LastLogWriteUtc, s.Problem }).ToList(),
            },
            Collected = new
            {
                FromUtc = extent?.From, ToUtc = extent?.To, Days = extent is { } x ? Math.Round((x.To - x.From).TotalDays, 1) : 0,
                LastPullUtc = state?.LastSuccessUtc,
                Gaps = gaps.OrderByDescending(g => g.Duration).Take(CheckLimits.MaxTop).Select(g => new { g.FromUtc, g.ToUtc, Minutes = (int)g.Duration.TotalMinutes }).ToList(),
                Sources = health?.Collectors.Select(c => new { c.Name, Status = c.Status.ToString(), c.LastSuccessUtc, c.Message }).ToList(),
            },
        };

        var summary = host is null
            ? "Host details not received yet."
            : string.Create(CultureInfo.InvariantCulture,
                $"{host.MachineName}: {host.OsProductName} (build {host.OsBuild}), {host.LogicalProcessors} logical CPUs, {Units.Bytes(host.TotalPhysicalMemoryBytes)} RAM, up {Units.Duration(TimeSpan.FromSeconds(host.UptimeSeconds))}");
        summary += string.Create(CultureInfo.InvariantCulture, $"; {sql.Count} SQL Server instance(s); {iis?.Sites.Count ?? 0} IIS site(s)");
        if (extent is { } d)
        {
            summary += string.Create(CultureInfo.InvariantCulture, $"; data from {d.From:yyyy-MM-dd HH:mm} to {d.To:yyyy-MM-dd HH:mm} UTC");
        }

        return Ok(summary + ".", data, notes);
    }

    private static AgentHealth? ParseHealth(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(json, ContractsJsonContext.Default.AgentHealth);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary><c>resource_summary(from,to)</c>: how busy the machine was, for sizing.</summary>
internal sealed class ResourceSummaryCheck(ToolboxContext context) : StoreCheck(context)
{
    private const double Gib = 1L << 30;
    private const double MinutesPerMonth = 30 * 24 * 60;

    public override string Name => "resource_summary";

    public override string Description =>
        "Average / 95th percentile / peak of CPU, RAM used and committed, disk IOPS, throughput and latency, network; data transferred (and per month); SQL Server memory and page life; disk space and growth.";

    public override async Task<CheckResult> RunAsync(CheckRequest request, CancellationToken cancellationToken)
    {
        var (range, notes) = Context.Window(request);
        var ct = cancellationToken;
        var host = await Context.HostAsync(ct).ConfigureAwait(false);
        var cpu = await Context.PointsAsync(MetricNames.CpuTotalPct, string.Empty, range, ct).ConfigureAwait(false);
        if (cpu.Count == 0)
        {
            return Unavailable($"No performance counters were collected {Describe(range)}.");
        }

        var stats = new List<MetricStats> { Stat("CPU", "%", cpu) };
        var available = await Context.PointsAsync(MetricNames.MemAvailableBytes, string.Empty, range, ct).ConfigureAwait(false);
        var committed = await Context.PointsAsync(MetricNames.MemCommittedBytes, string.Empty, range, ct).ConfigureAwait(false);
        if (host is { TotalPhysicalMemoryBytes: > 0 } h)
        {
            double total = h.TotalPhysicalMemoryBytes;
            stats.Add(Stat("RAM used", "GB", available, v => (total - v) / Gib));
            stats.Add(Stat("RAM used", "% of RAM", available, v => 100 * (total - v) / total));
            stats.Add(Stat("Memory committed", "% of RAM", committed, v => 100 * v / total));
        }
        else
        {
            notes = [.. notes, "Total RAM is not known yet (no host snapshot); RAM used cannot be computed."];
        }

        stats.Add(Stat("Memory committed", "GB", committed, v => v / Gib));
        stats.Add(Stat("Disk IOPS (all disks)", "IO/s", Sum(
            await Context.PointsAsync(MetricNames.DiskReadsPerSec, "_Total", range, ct).ConfigureAwait(false),
            await Context.PointsAsync(MetricNames.DiskWritesPerSec, "_Total", range, ct).ConfigureAwait(false))));
        stats.Add(Stat("Disk throughput (all disks)", "MB/s", Sum(
            await Context.PointsAsync(MetricNames.DiskReadBytesPerSec, "_Total", range, ct).ConfigureAwait(false),
            await Context.PointsAsync(MetricNames.DiskWriteBytesPerSec, "_Total", range, ct).ConfigureAwait(false)), v => v / 1e6));
        stats.Add(Stat("Disk read latency", "ms", await Context.PointsAsync(MetricNames.DiskReadLatencyMs, "_Total", range, ct).ConfigureAwait(false)));
        stats.Add(Stat("Disk write latency", "ms", await Context.PointsAsync(MetricNames.DiskWriteLatencyMs, "_Total", range, ct).ConfigureAwait(false)));
        var netIn = await Context.PointsAsync(MetricNames.NetBytesInPerSec, null, range, ct).ConfigureAwait(false);
        var netOut = await Context.PointsAsync(MetricNames.NetBytesOutPerSec, null, range, ct).ConfigureAwait(false);
        stats.Add(Stat("Network in", "Mbps", netIn, v => v * 8 / 1e6));
        stats.Add(Stat("Network out", "Mbps", netOut, v => v * 8 / 1e6));

        // Bytes moved: each minute's average rate × 60 s; the monthly figure scales the minutes that have data to 30 days.
        double inBytes = netIn.Sum(p => p.Avg * 60), outBytes = netOut.Sum(p => p.Avg * 60);
        var netMinutes = Math.Max(netIn.Count, netOut.Count);
        var web = (await Context.Store.ReadAsync("""
            SELECT SUM(count)::BIGINT, SUM(bytes_sent)::BIGINT, SUM(bytes_received)::BIGINT, COUNT(DISTINCT minute_utc)::BIGINT,
                   SUM(CASE WHEN bytes_sent IS NULL THEN count ELSE 0 END)::BIGINT FROM iis_requests
            WHERE agent_id = $id AND url IS NULL AND minute_utc >= $from AND minute_utc < $to;
            """, r => (Requests: r.Long(0) ?? 0, Sent: r.Long(1), Received: r.Long(2), Minutes: r.Long(3) ?? 0, WithoutBytes: r.Long(4) ?? 0), ct,
            ("id", Context.AgentId), ("from", range.FromUtc), ("to", range.ToUtc)).ConfigureAwait(false))[0];
        if (web.Requests > 0 && web.Sent is null)
        {
            notes = [.. notes, "IIS logs do not record bytes sent (sc-bytes), so web traffic volume is unknown."];
        }

        var transferred = new
        {
            NetworkInBytes = (long)inBytes,
            NetworkOutBytes = (long)outBytes,
            NetworkPerMonthBytes = netMinutes > 0 ? (long)((inBytes + outBytes) * MinutesPerMonth / netMinutes) : (long?)null,
            WebRequests = web.Requests,
            WebSentBytes = web.Sent,
            WebReceivedBytes = web.Received,
            WebSentPerMonthBytes = web.Sent is { } s && web.Minutes > 0 ? (long)(s * MinutesPerMonth / web.Minutes) : (long?)null,
            // Sent + received, scaled to 30 days like the network figure (the minutes with network data), so the two compare.
            WebPerMonthBytes = web.Sent is { } ws && netMinutes > 0 ? (long)((ws + (web.Received ?? 0)) * MinutesPerMonth / netMinutes) : (long?)null,
            WebRequestsWithoutBytes = web.WithoutBytes,
        };

        var sql = new List<object>();
        foreach (var instance in await Context.SqlInstancesAsync(ct).ConfigureAwait(false))
        {
            var held = await Context.PointsAsync(MetricNames.SqlTotalServerMemoryBytes, instance, range, ct).ConfigureAwait(false);
            var target = await Context.PointsAsync(MetricNames.SqlTargetServerMemoryBytes, instance, range, ct).ConfigureAwait(false);
            var ple = await Context.PointsAsync(MetricNames.SqlPageLifeExpectancyS, instance, range, ct).ConfigureAwait(false);
            if (held.Count + ple.Count > 0)
            {
                sql.Add(new
                {
                    Instance = instance,
                    MemoryHeld = Stat("SQL Server memory held", "GB", held, v => v / Gib),
                    MemoryTarget = Stat("SQL Server memory target", "GB", target, v => v / Gib),
                    PageLife = Stat("Page life expectancy", "s", ple),
                    PageLifeLowest = ple.Count > 0 ? ple.Min(p => p.Min) : (double?)null,
                });
            }
        }

        var disks = await Context.Store.ReadAsync("""
            SELECT volume, arg_max(total_bytes, ts_utc), arg_min(total_bytes - free_bytes, ts_utc), arg_max(total_bytes - free_bytes, ts_utc),
                   MIN(ts_utc), MAX(ts_utc)
            FROM disk_space WHERE agent_id = $id AND ts_utc >= $from AND ts_utc < $to GROUP BY volume ORDER BY volume;
            """, r =>
            {
                long total = r.GetInt64(1), first = r.GetInt64(2), last = r.GetInt64(3);
                var days = (r.Utc(5) - r.Utc(4)).TotalDays;
                return new
                {
                    Volume = r.GetString(0), TotalBytes = total, UsedBytes = last, UsedPct = total > 0 ? Math.Round(100.0 * last / total, 1) : 0,
                    GrowthBytes = last - first, GrowthPerDayBytes = days >= 1 ? (long)((last - first) / days) : (long?)null,
                };
            }, ct, ("id", Context.AgentId), ("from", range.FromUtc), ("to", range.ToUtc)).ConfigureAwait(false);

        var ram = stats.FirstOrDefault(s => s.Unit == "% of RAM" && s.Metric == "RAM used");
        var summary = string.Create(CultureInfo.InvariantCulture,
            $"{Describe(range)}: CPU avg {stats[0].Avg:0.#}% / p95 {stats[0].P95:0.#}% / peak {stats[0].Peak:0.#}%")
            + (ram is null ? string.Empty : string.Create(CultureInfo.InvariantCulture, $"; RAM used avg {ram.Avg:0.#}% / peak {ram.Peak:0.#}%"))
            + string.Create(CultureInfo.InvariantCulture, $"; network moved {Units.Bytes(inBytes + outBytes)}.");
        return Ok(summary, new { Window = range, Metrics = stats.Where(s => s.Minutes > 0).ToList(), Transferred = transferred, SqlServer = sql, Disks = disks },
            notes);
    }

    /// <summary>Statistics of the per-minute averages; the peak is the highest single sample (minute maximum).</summary>
    internal static MetricStats Stat(string metric, string unit, IReadOnlyList<SeriesPoint> points, Func<double, double>? f = null)
    {
        var mapped = f is null ? points : points.Select(p => p.Map(f)).ToList();
        var s = StatSummary.Of(mapped.Select(p => p.Avg));
        return s is null
            ? new MetricStats(metric, unit, 0, 0, 0, 0, 0)
            : new MetricStats(metric, unit, Round(s.Avg), Round(s.P95), Round(mapped.Max(p => p.Max)), Round(s.Min), s.Minutes);
    }

    /// <summary>Two series added minute by minute (minutes present in only one count as that one).</summary>
    internal static IReadOnlyList<SeriesPoint> Sum(IReadOnlyList<SeriesPoint> a, IReadOnlyList<SeriesPoint> b) =>
        [.. a.Concat(b).GroupBy(p => p.TimeUtc).OrderBy(g => g.Key)
            .Select(g => new SeriesPoint(g.Key, g.Sum(p => p.Avg), g.Sum(p => p.Min), g.Sum(p => p.Max)))];

    private static double Round(double v) => Math.Round(v, 2);
}

/// <summary><c>find_spikes(from,to,metric,top)</c>: the worst minutes and periods of one metric.</summary>
internal sealed class FindSpikesCheck(ToolboxContext context) : StoreCheck(context)
{
    private static readonly string[] s_metrics = ["cpu", "memory", "ple", "disk_latency", "network"];

    public override string Name => "find_spikes";

    public override string Description =>
        "Worst minutes and longest busy periods for CPU, memory, disk latency or network; for page life, the sharpest drops.";

    public override IReadOnlyList<CheckParameter> Parameters =>
    [
        CheckParameters.Window,
        new("metric", CheckParameterKind.Metric, true, "What to look at.", s_metrics),
        new("threshold", CheckParameterKind.Threshold, false,
            "Periods are runs of minutes at or above this value, in the metric's unit (default: CPU 80 %, memory 90 % used, disk latency 20 ms, network its 95th percentile). For page life: the smallest drop in % (default 50)."),
        CheckParameters.Top,
    ];

    public override async Task<CheckResult> RunAsync(CheckRequest request, CancellationToken cancellationToken)
    {
        var metric = request.Metric?.Trim().ToLowerInvariant();
        if (metric is null || Array.IndexOf(s_metrics, metric) < 0)
        {
            return Unavailable($"Choose a metric: {string.Join(", ", s_metrics)}.");
        }

        var (range, notes) = Context.Window(request);
        var top = CheckLimits.Top(request);
        var ct = cancellationToken;

        if (metric == "ple")
        {
            var minDrop = Math.Clamp(request.Threshold ?? 50, 1, 100);
            var drops = new List<object>();
            foreach (var instance in await Context.SqlInstancesAsync(ct).ConfigureAwait(false))
            {
                var series = await Context.MinutesAsync(MetricNames.SqlPageLifeExpectancyS, instance, range, ct).ConfigureAwait(false);
                if (series.Count > 0)
                {
                    drops.Add(new { Instance = instance, Lowest = SpikeFinder.WorstMinutes(series.Select(m => m with { Value = -m.Value }), 1)
                        .Select(m => new { m.MinuteUtc, Seconds = -m.Value }).FirstOrDefault(), Drops = SpikeFinder.Drops(series, minDrop, top) });
                }
            }

            return drops.Count == 0
                ? Unavailable($"No SQL Server page life data {Describe(range)}.")
                : Ok(string.Create(CultureInfo.InvariantCulture, $"Page life drops of {minDrop:0.#}% or more {Describe(range)}, per instance."), new { Window = range, MinDropPct = minDrop, Instances = drops },
                    notes);
        }

        var (values, unit, threshold, label) = await SeriesAsync(metric, range, ct).ConfigureAwait(false);
        if (values.Count == 0)
        {
            return Unavailable($"No {label} data {Describe(range)}.");
        }

        threshold = request.Threshold ?? threshold ?? StatSummary.Of(values.Select(v => v.Value))!.P95;
        var worst = SpikeFinder.WorstMinutes(values, top);
        var periods = SpikeFinder.WorstPeriods(values, threshold.Value, top);
        var summary = string.Create(CultureInfo.InvariantCulture,
            $"{label} {Describe(range)}: worst minute {worst[0].Value:0.#} {unit} at {worst[0].MinuteUtc:yyyy-MM-dd HH:mm} UTC; {periods.Count} period(s) at or above {threshold:0.#} {unit}.");
        return Ok(summary, new { Window = range, Metric = metric, Unit = unit, Threshold = Math.Round(threshold.Value, 2), WorstMinutes = worst, Periods = periods },
            notes);
    }

    private async Task<(IReadOnlyList<MinuteValue> Values, string Unit, double? Threshold, string Label)> SeriesAsync(string metric, TimeRange range,
        CancellationToken ct)
    {
        switch (metric)
        {
            case "cpu":
                return (await Context.MinutesAsync(MetricNames.CpuTotalPct, string.Empty, range, ct).ConfigureAwait(false), "%", 80, "CPU");
            case "memory":
                var host = await Context.HostAsync(ct).ConfigureAwait(false);
                var available = await Context.MinutesAsync(MetricNames.MemAvailableBytes, string.Empty, range, ct).ConfigureAwait(false);
                if (host is not { TotalPhysicalMemoryBytes: > 0 } h)
                {
                    return ([], "%", null, "memory (total RAM not yet known)");
                }

                double total = h.TotalPhysicalMemoryBytes;
                return ([.. available.Select(m => m with { Value = Math.Round(100 * (total - m.Value) / total, 2) })], "% of RAM used", 90, "Memory");
            case "disk_latency":
                var read = await Context.MinutesAsync(MetricNames.DiskReadLatencyMs, "_Total", range, ct).ConfigureAwait(false);
                var write = await Context.MinutesAsync(MetricNames.DiskWriteLatencyMs, "_Total", range, ct).ConfigureAwait(false);
                return ([.. read.Concat(write).GroupBy(m => m.MinuteUtc).OrderBy(g => g.Key).Select(g => new MinuteValue(g.Key, g.Max(m => m.Value)))],
                    "ms", 20, "Disk latency (worse of read and write)");
            default:
                var netIn = await Context.MinutesAsync(MetricNames.NetBytesInPerSec, null, range, ct).ConfigureAwait(false);
                var netOut = await Context.MinutesAsync(MetricNames.NetBytesOutPerSec, null, range, ct).ConfigureAwait(false);
                return ([.. netIn.Concat(netOut).GroupBy(m => m.MinuteUtc).OrderBy(g => g.Key)
                    .Select(g => new MinuteValue(g.Key, Math.Round(g.Sum(m => m.Value) * 8 / 1e6, 2)))], "Mbps", null, "Network (in + out)");
        }
    }
}

/// <summary><c>end_of_support</c>: support end dates of the installed Windows and SQL Server versions.</summary>
internal sealed class EndOfSupportCheck(ToolboxContext context) : StoreCheck(context)
{
    public override string Name => "end_of_support";

    public override string Description => "Mainstream and extended support end dates for the installed Windows Server and SQL Server versions (table shipped with the tool).";

    public override IReadOnlyList<CheckParameter> Parameters => [];

    public override async Task<CheckResult> RunAsync(CheckRequest request, CancellationToken cancellationToken)
    {
        var today = DateOnly.FromDateTime(Context.NowUtc);
        var host = await Context.HostAsync(cancellationToken).ConfigureAwait(false);
        var items = new List<SupportStatus>();
        if (host is not null)
        {
            items.Add(EndOfSupport.Windows(host.OsProductName, host.OsBuild, today));
        }

        foreach (var instance in await Context.SqlInstancesAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await Context.SqlConfigAsync(instance, cancellationToken).ConfigureAwait(false) is { } c)
            {
                items.Add(EndOfSupport.SqlServer($"SQL Server {c.Version} {c.Edition} ({instance})", c.MajorVersion, today));
            }
        }

        if (items.Count == 0)
        {
            return Unavailable("Neither the Windows version nor a SQL Server version has been collected yet.");
        }

        var notes = new List<string>();
        if (today.DayNumber - EndOfSupport.TableAsOf.DayNumber > EndOfSupport.SoonDays)
        {
            notes.Add($"The support date table is from {EndOfSupport.TableAsOf:yyyy-MM-dd}; newer versions may be missing. Check the vendor's lifecycle page.");
        }

        var summary = string.Join("; ", items.Select(s => s.Dates is null
            ? $"{s.Installed}: not in the date table"
            : string.Create(CultureInfo.InvariantCulture, $"{s.Dates.Product}: {s.State}, extended support ends {s.Dates.ExtendedEnd:yyyy-MM-dd}")));
        return Ok(summary + ".", new { Today = today, TableAsOf = EndOfSupport.TableAsOf, Products = items }, notes);
    }
}
