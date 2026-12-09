using SysLense.Contracts.Api;
using SysLense.Contracts.Payloads;
using SysLense.Core.Health;
using SysLense.Core.Iis;
using SysLense.Core.Timeline;
using SysLense.Server.Configuration;
using SysLense.Server.Storage;

namespace SysLense.Server.Dashboard;

/// <summary>One series drawn in a chart lane.</summary>
/// <param name="Label">Legend label.</param>
/// <param name="ColorIndex">Palette slot (CSS class <c>c{n}</c>).</param>
/// <param name="Points">Bucketed points.</param>
/// <param name="ShowBand">Draw the min–max band behind the average line.</param>
public sealed record ChartSeries(string Label, int ColorIndex, IReadOnlyList<SeriesPoint> Points, bool ShowBand);

/// <summary>A horizontal lane of the timeline sharing one value axis.</summary>
/// <param name="Title">Lane title.</param>
/// <param name="Unit">Unit for labels ("%", "ms", "Mbps", "GB").</param>
/// <param name="Series">Series in the lane.</param>
/// <param name="FloorMax">Minimum axis maximum (e.g. 100 for percentages).</param>
public sealed record ChartLane(string Title, string Unit, IReadOnlyList<ChartSeries> Series, double FloorMax)
{
    /// <summary>The value axis covering every point's maximum.</summary>
    public AxisScale Axis => AxisScale.Nice(Series.SelectMany(s => s.Points).Select(p => p.Max).DefaultIfEmpty(0).Max(), 4, FloorMax);
}

/// <summary>Everything the Timeline page draws.</summary>
internal sealed record TimelineModel(
    AgentConfig Agent,
    TimeRange Range,
    TimeSpan Bucket,
    TimeZoneInfo Zone,
    IReadOnlyList<ChartLane> Lanes)
{
    public bool HasData => Lanes.Any(l => l.Series.Any(s => s.Points.Count > 0));
}

/// <summary>A small 24-hour trend on the Overview.</summary>
public sealed record SparklineData(string Label, string Unit, IReadOnlyList<SeriesPoint> Points, double FloorMax)
{
    public double? Current => Points.Count > 0 ? Points[^1].Avg : null;

    public double? Peak => Points.Count > 0 ? Points.Max(p => p.Max) : null;
}

/// <summary>One agent on the Overview.</summary>
internal sealed record AgentCard(
    AgentConfig Agent,
    AgentStateRow? State,
    AgentHealth? Health,
    AgentStateResult Evaluation,
    HostSnapshotPayload? Host,
    VolumeSpace? FullestVolume,
    IReadOnlyList<SparklineData> Sparklines,
    TimeRange SparklineRange,
    IReadOnlyList<IngestEvent> RecentEvents,
    IReadOnlyList<SiteAdvice> IisAdvice,
    IReadOnlyList<SqlInstanceAdvice> SqlAdvice,
    IReadOnlyList<SqlInstanceStatus> SqlProblems,
    LogHints Logs,
    string? SetupProblem);

/// <summary>A site that should log more fields, with the exact fix (IIS-CFG-001).</summary>
internal sealed record SiteAdvice(IisSiteInfo Site, FixAdvice Advice);

/// <summary>IIS totals over the Requests window.</summary>
internal sealed record IisTotals(long Requests, long ServerErrors, double? AvgMs, double? P95MaxMs, long Minutes);

/// <summary>Everything the Requests page shows.</summary>
internal sealed record RequestsModel(
    AgentConfig Agent,
    TimeRange Range,
    TimeZoneInfo Zone,
    IisSitesPayload? Sites,
    IReadOnlyList<SiteAdvice> Advice,
    IisTotals Totals,
    IReadOnlyList<IisUrlSummary> TopUrls,
    IReadOnlyList<IisClientSummary> TopClients,
    IReadOnlyList<IisClientSummary> TopNotFoundClients,
    IReadOnlyList<IisRequestSample> Slowest,
    IReadOnlyList<IisRequestSample> ServerErrors);
