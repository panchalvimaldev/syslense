using System.Text.Json;
using Microsoft.Extensions.Options;
using SysLense.Contracts;
using SysLense.Contracts.Api;
using SysLense.Contracts.Payloads;
using SysLense.Core.Health;
using SysLense.Core.Iis;
using SysLense.Core.Timeline;
using SysLense.Server.Agents;
using SysLense.Server.Configuration;
using SysLense.Server.Storage;

namespace SysLense.Server.Dashboard;

/// <summary>Read-side queries for the UI: Overview cards and Timeline lanes (metrics only in Phase 2).</summary>
internal sealed partial class DashboardQueries(DuckDbStore store, IOptionsMonitor<ServerOptions> options, TimeProvider time)
{
    public const int TimelineMaxPoints = 480;

    public DateTime NowUtc => time.GetUtcNow().UtcDateTime;

    /// <summary>The local Agent (SPEC §2) and, if it cannot be imported from yet, why.</summary>
    public LocalAgentStatus Local => LocalAgent.Resolve(options.CurrentValue.Agent);

    /// <summary>The local Agent; its id keys every query.</summary>
    public AgentConfig Agent => Local.Agent;

    private AgentConfig? FindAgent(string agentId) =>
        string.Equals(agentId, LocalAgent.Id, StringComparison.OrdinalIgnoreCase) ? Agent : null;

    /// <summary>The Overview card of the server (SPEC §2: one server, the local Agent).</summary>
    public async Task<AgentCard> GetOverviewAsync(CancellationToken cancellationToken)
    {
        var now = NowUtc;
        var o = options.CurrentValue;
        var local = LocalAgent.Resolve(o.Agent);
        var agent = local.Agent;

        var state = await store.GetAgentStateAsync(agent.Id, cancellationToken).ConfigureAwait(false);
        var health = ParseHealth(state?.HealthJson);
        var host = await store.GetLatestHostSnapshotAsync(agent.Id, cancellationToken).ConfigureAwait(false);
        var volumes = await store.GetLatestDiskSpaceAsync(agent.Id, cancellationToken).ConfigureAwait(false);
        var fullest = volumes.Where(v => v.TotalBytes > 0).OrderBy(v => (double)v.FreeBytes / v.TotalBytes).FirstOrDefault();
        var interval = TimeSpan.FromSeconds(agent.PullIntervalSeconds ?? o.Ingest.DefaultPullIntervalSeconds);

        var input = new AgentStateInput(
            agent.Enabled, interval, state?.LastAttemptUtc, state?.LastSuccessUtc, state?.LastError,
            state?.ClockSkewSeconds is { } s ? TimeSpan.FromSeconds(s) : null,
            health?.Collectors.Where(c => c.Status == CollectorStatus.Degraded).Select(c => c.Name).ToList() ?? [],
            health?.Collectors.Where(c => c.Status == CollectorStatus.Failed).Select(c => c.Name).ToList() ?? [],
            health is { Storage.MaxSizeBytes: > 0 } h ? (double)h.Storage.SizeBytes / h.Storage.MaxSizeBytes : null);

        var events = await store.GetRecentEventsAsync(agent.Id, 3, cancellationToken).ConfigureAwait(false);
        var advice = Advice(await store.GetLatestIisSitesAsync(agent.Id, cancellationToken).ConfigureAwait(false));
        var (sqlAdvice, sqlProblems) = await SqlHintsAsync(agent.Id, cancellationToken).ConfigureAwait(false);
        var logHints = await LogHintsAsync(agent.Id, now, cancellationToken).ConfigureAwait(false);
        return new AgentCard(agent, state, health, AgentStateEvaluator.Evaluate(input, now), host, fullest, events, advice,
            sqlAdvice, sqlProblems, logHints, local.Problem);
    }

    /// <summary>The Overview charts (SPEC §7), in this order; lanes without data (no IIS, no SQL Server) are left out.</summary>
    private static readonly string[] s_overviewLanes =
    [
        "CPU", "Memory", "Available memory", "SQL Server memory (total vs target)", "SQL page life expectancy", "Disk latency (all disks)",
        "IIS requests (all sites)",
    ];

    /// <summary>The last 24 hours for the Overview: CPU, RAM, SQL Server memory and page life, disk latency, requests/s.</summary>
    public async Task<TimelineModel?> GetLast24HoursAsync(CancellationToken cancellationToken)
    {
        var range = TimeRange.Last(TimeSpan.FromHours(24), MinuteAggregatorFloor(NowUtc) + TimeSpan.FromMinutes(1));
        var model = await GetTimelineAsync(Agent.Id, range, cancellationToken).ConfigureAwait(false);
        return model is null ? null : model with
        {
            Lanes = [.. model.Lanes.Where(l => Array.IndexOf(s_overviewLanes, l.Title) >= 0).OrderBy(l => Array.IndexOf(s_overviewLanes, l.Title))],
        };
    }

    public async Task<TimelineModel?> GetTimelineAsync(string agentId, TimeRange range, CancellationToken cancellationToken)
    {
        var agent = FindAgent(agentId);
        if (agent is null)
        {
            return null;
        }

        var bucket = BucketPolicy.Choose(range, TimelineMaxPoints);
        var host = await store.GetLatestHostSnapshotAsync(agent.Id, cancellationToken).ConfigureAwait(false);
        var state = await store.GetAgentStateAsync(agent.Id, cancellationToken).ConfigureAwait(false);
        var zone = DisplayTimeZone.Resolve(state?.TimeZoneId ?? host?.TimeZoneId);

        Task<IReadOnlyList<SeriesPoint>> Q(string metric, string? instance = null) =>
            store.GetSeriesAsync(agent.Id, metric, instance, range, bucket, cancellationToken);

        var cpu = new ChartLane("CPU", "%",
        [
            new ChartSeries("Total", 0, await Q(MetricNames.CpuTotalPct, string.Empty).ConfigureAwait(false), ShowBand: true),
            new ChartSeries("Busiest core", 1, await Q(MetricNames.CpuCoreMaxPct, string.Empty).ConfigureAwait(false), ShowBand: false),
        ], 100);

        ChartLane memory;
        var available = await Q(MetricNames.MemAvailableBytes, string.Empty).ConfigureAwait(false);
        if (host is { TotalPhysicalMemoryBytes: > 0 } h)
        {
            double total = h.TotalPhysicalMemoryBytes;
            var committed = await Q(MetricNames.MemCommittedBytes, string.Empty).ConfigureAwait(false);
            memory = new ChartLane("Memory", "%",
            [
                new ChartSeries("Used % of RAM", 0, available.Select(p => p.Map(v => Derived.MemoryUsedPercent(v, total))).ToList(), ShowBand: true),
                new ChartSeries("Committed % of RAM", 1, committed.Select(p => p.Map(v => 100 * v / total)).ToList(), ShowBand: false),
            ], 100);
        }
        else
        {
            memory = new ChartLane("Available memory", "GB",
                [new ChartSeries("Available", 0, available.Select(p => p.Map(v => v / (1L << 30))).ToList(), ShowBand: true)], 1);
        }

        var disk = new ChartLane("Disk latency (all disks)", "ms",
        [
            new ChartSeries("Read", 0, await Q(MetricNames.DiskReadLatencyMs, "_Total").ConfigureAwait(false), ShowBand: true),
            new ChartSeries("Write", 1, await Q(MetricNames.DiskWriteLatencyMs, "_Total").ConfigureAwait(false), ShowBand: true),
        ], 10);

        var network = new ChartLane("Network (all adapters)", "Mbps",
        [
            new ChartSeries("In", 0, Mbps(await Q(MetricNames.NetBytesInPerSec).ConfigureAwait(false)), ShowBand: true),
            new ChartSeries("Out", 1, Mbps(await Q(MetricNames.NetBytesOutPerSec).ConfigureAwait(false)), ShowBand: true),
        ], 1);

        var lanes = new List<ChartLane> { cpu, memory, disk, network };
        lanes.AddRange(await IisLanesAsync(agent.Id, range, bucket, cancellationToken).ConfigureAwait(false));
        lanes.AddRange(await SqlLanesAsync(agent.Id, range, bucket, cancellationToken).ConfigureAwait(false));
        lanes.AddRange(await LogLanesAsync(agent.Id, range, bucket, cancellationToken).ConfigureAwait(false));
        return new TimelineModel(agent, range, bucket, zone, lanes);
    }

    public const int RequestsTopN = 25;
    public const int RequestsSamples = 50;

    public async Task<RequestsModel?> GetRequestsAsync(string agentId, TimeRange range, CancellationToken cancellationToken)
    {
        var agent = FindAgent(agentId);
        if (agent is null)
        {
            return null;
        }

        var state = await store.GetAgentStateAsync(agent.Id, cancellationToken).ConfigureAwait(false);
        var host = state?.TimeZoneId is null ? await store.GetLatestHostSnapshotAsync(agent.Id, cancellationToken).ConfigureAwait(false) : null;
        var zone = DisplayTimeZone.Resolve(state?.TimeZoneId ?? host?.TimeZoneId);
        var sites = await store.GetLatestIisSitesAsync(agent.Id, cancellationToken).ConfigureAwait(false);
        var minutes = await store.GetIisMinuteTotalsAsync(agent.Id, range, cancellationToken).ConfigureAwait(false);

        return new RequestsModel(agent, range, zone, sites, Advice(sites), Totals(minutes),
            await store.GetIisTopUrlsAsync(agent.Id, range, RequestsTopN, cancellationToken).ConfigureAwait(false),
            await store.GetIisTopClientsAsync(agent.Id, range, IisClientOrder.Requests, RequestsTopN, cancellationToken).ConfigureAwait(false),
            (await store.GetIisTopClientsAsync(agent.Id, range, IisClientOrder.NotFound, 10, cancellationToken).ConfigureAwait(false))
                .Where(c => c.Status404 > 0).ToList(),
            await store.GetIisSamplesAsync(agent.Id, range, IisSampleFilter.Slowest, RequestsSamples, cancellationToken).ConfigureAwait(false),
            await store.GetIisSamplesAsync(agent.Id, range, IisSampleFilter.ServerErrors, RequestsSamples, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>IIS-CFG-001 advice for every collected site that misses useful fields.</summary>
    internal static IReadOnlyList<SiteAdvice> Advice(IisSitesPayload? sites) =>
        sites?.Sites
            .Where(s => s.Problem is null && s.MissingUsefulFields.Count > 0)
            .Select(s => IisLoggingAdvice.ForSite(s.Name, s.ConfiguredFields.ToList(), s.MissingUsefulFields.ToList()) is { } a ? new SiteAdvice(s, a) : null)
            .OfType<SiteAdvice>()
            .ToList() ?? [];

    internal static IisTotals Totals(IReadOnlyList<IisMinuteTotal> minutes)
    {
        var timed = minutes.Where(m => m.TimeSumMs is not null).ToList();
        var timedCount = timed.Sum(m => m.TimedCount);
        return new IisTotals(
            minutes.Sum(m => m.Count),
            minutes.Sum(m => m.ServerErrors),
            timedCount > 0 ? timed.Sum(m => m.TimeSumMs!.Value) / timedCount : null,
            minutes.Max(m => m.P95Ms),
            minutes.Count);
    }

    /// <summary>Requests and time-taken lanes, when the agent has IIS (or sent IIS data in the window).</summary>
    private async Task<IReadOnlyList<ChartLane>> IisLanesAsync(string agentId, TimeRange range, TimeSpan bucket, CancellationToken ct)
    {
        var minutes = await store.GetIisMinuteTotalsAsync(agentId, range, ct).ConfigureAwait(false);
        if (minutes.Count == 0)
        {
            var sites = await store.GetLatestIisSitesAsync(agentId, ct).ConfigureAwait(false);
            if (sites is not { IisInstalled: true })
            {
                return [];
            }
        }

        var s = IisTraffic.Build(minutes, range, bucket, NowUtc);
        return
        [
            new ChartLane("IIS requests (all sites)", "req/s",
            [
                new ChartSeries("Requests", 0, s.RequestsPerSecond, ShowBand: true),
                new ChartSeries("5xx", 1, s.ServerErrorsPerMinute.Select(p => p.Map(v => v / 60)).ToList(), ShowBand: false),
            ], 1),
            new ChartLane("IIS time-taken", "ms",
            [
                new ChartSeries("p95", 0, s.P95TimeMs, ShowBand: false),
                new ChartSeries("Average", 1, s.AvgTimeMs, ShowBand: true),
            ], 100),
        ];
    }

    private static List<SeriesPoint> Mbps(IReadOnlyList<SeriesPoint> bytesPerSecond) =>
        bytesPerSecond.Select(p => p.Map(Derived.BytesPerSecondToMbps)).ToList();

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

    private static DateTime MinuteAggregatorFloor(DateTime utc) =>
        new(utc.Ticks - (utc.Ticks % TimeSpan.TicksPerMinute), DateTimeKind.Utc);
}
