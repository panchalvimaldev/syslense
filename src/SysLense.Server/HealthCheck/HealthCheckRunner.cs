using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Options;
using SysLense.Contracts;
using SysLense.Core.HealthCheck;
using SysLense.Core.Timeline;
using SysLense.Core.Toolbox;
using SysLense.Server.Configuration;
using SysLense.Server.Storage;
using SysLense.Server.Toolbox;

namespace SysLense.Server.HealthCheck;

/// <summary>
/// Runs the health check (SPEC §6): every check over the period (stage 1), a closer look at the worst moments
/// (stage 2), then the fixed rules, sizing and the report, which is saved. Read-only like the checks it runs.
/// </summary>
internal sealed partial class HealthCheckRunner(ToolboxRunner toolbox, ToolboxContext context, IOptionsMonitor<ServerOptions> options,
    ILogger<HealthCheckRunner> logger) : IDisposable
{
    /// <summary>Rows asked of each stage-1 check.</summary>
    private const int StageOneTop = CheckLimits.MaxTop;

    /// <summary>Rows asked of each check in a moment.</summary>
    private const int MomentTop = 10;

    /// <summary>Minutes shown either side of a moment in its chart.</summary>
    private const int ChartMarginMinutes = 30;

    private readonly SemaphoreSlim _gate = new(1, 1);

    public void Dispose() => _gate.Dispose();

    /// <summary>Whether a health check is running now.</summary>
    public bool IsRunning => _gate.CurrentCount == 0;

    /// <summary>Runs and saves a health check over [<paramref name="fromUtc"/>, <paramref name="toUtc"/>) (at most 45 days, ending now at the latest).</summary>
    /// <param name="trigger">"manual" or "daily".</param>
    public async Task<HealthReport> RunAsync(DateTime fromUtc, DateTime toUtc, string trigger, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = context.NowUtc;
            toUtc = Min(DateTime.SpecifyKind(toUtc, DateTimeKind.Utc), now);
            fromUtc = DateTime.SpecifyKind(fromUtc, DateTimeKind.Utc);
            if (toUtc - fromUtc > CheckLimits.MaxWindow)
            {
                fromUtc = toUtc - CheckLimits.MaxWindow;
            }

            if (fromUtc >= toUtc)
            {
                throw new ArgumentException("The period's start must be before its end.", nameof(fromUtc));
            }

            var started = DateTime.UtcNow;
            var settings = options.CurrentValue.Health.Clone();
            var host = await context.HostAsync(ct).ConfigureAwait(false);
            var zone = DisplayTimeZone.Resolve(host?.TimeZoneId);
            var range = new TimeRange(fromUtc, toUtc);
            var problems = new List<string>();

            var checks = await StageOneAsync(range, settings, ct).ConfigureAwait(false);
            var charts = await HourlyChartsAsync(range, settings, ct).ConfigureAwait(false);
            var first = new HealthContext(fromUtc, toUtc, now, settings, zone, checks, null, charts);

            var moments = new List<MomentData>();
            foreach (var window in Moments.Pick(first))
            {
                moments.Add(await MomentAsync(window, checks, ct).ConfigureAwait(false));
            }

            var ctx = new HealthContext(fromUtc, toUtc, now, settings, zone, checks, moments, charts);
            var findings = HealthRules.Evaluate(ctx, problems);
            var notes = await context.Store.GetServerNotesAsync(ct).ConfigureAwait(false);
            var report = ReportBuilder.Build(NewId(now), trigger, ctx, findings, notes, [], problems);
            var names = Names(checks.Values.Concat(moments.SelectMany(m => m.Checks.Values)), host?.MachineName)
                .Concat(await SchemaNamesAsync(ct).ConfigureAwait(false)).Distinct();
            report = report with { Names = Anonymiser.UsedNames(report, names) };
            await context.Store.SaveHealthReportAsync(report, ct).ConfigureAwait(false);
            LogDone(logger, report.Id, trigger, report.Findings.Count, (DateTime.UtcNow - started).TotalSeconds);
            return report;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Every check over the whole period, keyed as <see cref="CheckKeys"/>.</summary>
    private async Task<Dictionary<string, CheckOutput>> StageOneAsync(TimeRange range, HealthSettings s, CancellationToken ct)
    {
        var request = new CheckRequest(range.FromUtc, range.ToUtc, Top: StageOneTop);
        var plan = new List<(string Key, string Check, CheckRequest Request)>
        {
            (CheckKeys.Overview, "server_overview", request),
            (CheckKeys.Resources, "resource_summary", request),
            (CheckKeys.SpikesCpu, "find_spikes", request with { Metric = "cpu", Threshold = s.CpuBurstPct, Top = 20 }),
            (CheckKeys.SpikesMemory, "find_spikes", request with { Metric = "memory", Top = 20 }),
            (CheckKeys.SpikesPle, "find_spikes", request with { Metric = "ple", Threshold = s.PageLifeDropPct, Top = 20 }),
            (CheckKeys.SpikesDisk, "find_spikes", request with { Metric = "disk_latency", Top = 20 }),
            (CheckKeys.SpikesNetwork, "find_spikes", request with { Metric = "network", Top = 20 }),
            (CheckKeys.IisTraffic, "iis_traffic", request),
            (CheckKeys.IisRequests, "iis_requests_window", request with { Top = 20 }),
            (CheckKeys.IisScanners, "iis_scanners", request),
            (CheckKeys.IisConfig, "iis_config", request),
            (CheckKeys.SqlMemory, "sql_memory", request),
            (CheckKeys.SqlTopDuration, "sql_top_queries", request with { By = "duration", Top = 20 }),
            (CheckKeys.SqlTopCpu, "sql_top_queries", request with { By = "cpu", Top = 20 }),
            (CheckKeys.SqlRunning, "sql_running_samples", request with { Top = 20 }),
            (CheckKeys.SqlJobs, "sql_jobs", request),
            (CheckKeys.SqlBackups, "sql_backups", request),
            (CheckKeys.SqlIndexUsage, "sql_index_usage", request),
            (CheckKeys.SqlMaintenance, "sql_index_maintenance", request),
            (CheckKeys.SqlHeaps, "sql_heaps", request),
            (CheckKeys.SqlConfig, "sql_config", request),
            (CheckKeys.WindowsEvents, "windows_events", request),
            (CheckKeys.ScheduledTasks, "scheduled_tasks", request),
            (CheckKeys.CustomLogs, "custom_log", request),
            (CheckKeys.EndOfSupport, "end_of_support", request),
        };

        var outputs = new Dictionary<string, CheckOutput>(StringComparer.Ordinal);
        foreach (var (key, check, req) in plan)
        {
            outputs[key] = await RunCheckAsync(check, req, ct).ConfigureAwait(false);
        }

        foreach (var source in Sources(outputs[CheckKeys.CustomLogs]))
        {
            outputs[CheckKeys.CustomLog(source)] = await RunCheckAsync("custom_log", request with { Source = source }, ct).ConfigureAwait(false);
        }

        return outputs;
    }

    /// <summary>Stage 2: the window checks over the moment (plus its look-back), and its minute chart.</summary>
    private async Task<MomentData> MomentAsync(MomentWindow w, Dictionary<string, CheckOutput> stageOne, CancellationToken ct)
    {
        var request = new CheckRequest(w.LookFromUtc, w.ToUtc, Top: MomentTop);
        var outputs = new Dictionary<string, CheckOutput>(StringComparer.Ordinal)
        {
            [CheckKeys.IisRequests] = await RunCheckAsync("iis_requests_window", request, ct).ConfigureAwait(false),
            [CheckKeys.SqlRunning] = await RunCheckAsync("sql_running_samples", request, ct).ConfigureAwait(false),
            [CheckKeys.SqlTopCpu] = await RunCheckAsync("sql_top_queries", request with { By = "cpu" }, ct).ConfigureAwait(false),

            // Jobs that started up to a day earlier can still be running in the moment.
            [CheckKeys.SqlJobs] = await RunCheckAsync("sql_jobs", request with { FromUtc = w.LookFromUtc.AddHours(-24), Top = CheckLimits.MaxTop }, ct)
                .ConfigureAwait(false),
        };
        if (stageOne.TryGetValue(CheckKeys.CustomLogs, out var logs))
        {
            foreach (var source in Sources(logs))
            {
                // A day more, so a job that ended after the moment is not shown as still running.
                var logs24 = request with { Source = source, ToUtc = Min(w.ToUtc.AddHours(24), context.NowUtc) };
                outputs[CheckKeys.CustomLog(source)] = await RunCheckAsync("custom_log", logs24, ct).ConfigureAwait(false);
            }
        }

        var chartRange = new TimeRange(w.LookFromUtc.AddMinutes(-ChartMarginMinutes), Min(w.ToUtc.AddMinutes(ChartMarginMinutes), context.NowUtc));
        var chart = await ChartAsync(w.Metric, w.Instance, chartRange, TimeSpan.FromMinutes(1), null, ct).ConfigureAwait(false);
        return new MomentData(w, outputs, chart is null ? null : chart with { MarkFromUtc = w.FromUtc, MarkToUtc = w.ToUtc });
    }

    /// <summary>Hourly CPU, RAM used, disk latency, network and page life (first SQL Server instance) over the period.</summary>
    private async Task<IReadOnlyList<Chart>> HourlyChartsAsync(TimeRange range, HealthSettings s, CancellationToken ct)
    {
        var hour = TimeSpan.FromHours(1);
        var instances = await context.SqlInstancesAsync(ct).ConfigureAwait(false);
        var list = new List<Chart?>
        {
            await ChartAsync("cpu", null, range, hour, s.CpuBurstPct, ct).ConfigureAwait(false),
            await ChartAsync("memory", null, range, hour, null, ct).ConfigureAwait(false),
            await ChartAsync("disk_latency", null, range, hour, null, ct).ConfigureAwait(false),
            await ChartAsync("network", null, range, hour, null, ct).ConfigureAwait(false),
        };
        foreach (var instance in instances.Take(1))
        {
            list.Add(await ChartAsync("ple", instance, range, hour, null, ct).ConfigureAwait(false));
        }

        return [.. list.OfType<Chart>()];
    }

    /// <summary>One metric (the find_spikes names) bucketed; null when there is no data.</summary>
    private async Task<Chart?> ChartAsync(string metric, string? instance, TimeRange range, TimeSpan bucket, double? guide, CancellationToken ct)
    {
        IReadOnlyList<ChartPoint> points;
        string title, unit;
        switch (metric)
        {
            case "cpu":
                (title, unit) = (ChartTitles.Cpu, "%");
                points = Points(await Series(MetricNames.CpuTotalPct, string.Empty).ConfigureAwait(false));
                break;
            case "memory":
                (title, unit) = (ChartTitles.RamUsed, "%");
                var total = (double?)(await context.HostAsync(ct).ConfigureAwait(false))?.TotalPhysicalMemoryBytes ?? 0;
                if (total <= 0)
                {
                    return null;
                }

                points = [.. (await Series(MetricNames.MemAvailableBytes, string.Empty).ConfigureAwait(false))
                    .Select(p => new ChartPoint(p.TimeUtc, Round(100 * (total - p.Avg) / total), Round(100 * (total - p.Min) / total)))];
                break;
            case "disk_latency":
                (title, unit) = (ChartTitles.DiskLatency, "ms");
                var read = await Series(MetricNames.DiskReadLatencyMs, "_Total").ConfigureAwait(false);
                var write = await Series(MetricNames.DiskWriteLatencyMs, "_Total").ConfigureAwait(false);
                points = [.. read.Concat(write).GroupBy(p => p.TimeUtc).OrderBy(g => g.Key)
                    .Select(g => new ChartPoint(g.Key, Round(g.Max(p => p.Avg)), Round(g.Max(p => p.Max))))];
                break;
            case "ple":
                (title, unit) = (ChartTitles.PageLife, "s");
                // Low is bad here: the band shows the lowest value, so an hour with a collapse is visible.
                points = [.. (await Series(MetricNames.SqlPageLifeExpectancyS, instance ?? string.Empty).ConfigureAwait(false))
                    .Select(p => new ChartPoint(p.TimeUtc, Round(p.Avg), Round(p.Min)))];
                break;
            default:
                (title, unit) = (ChartTitles.Network, "Mbps");
                var netIn = await Series(MetricNames.NetBytesInPerSec, null).ConfigureAwait(false);
                var netOut = await Series(MetricNames.NetBytesOutPerSec, null).ConfigureAwait(false);
                points = [.. netIn.Concat(netOut).GroupBy(p => p.TimeUtc).OrderBy(g => g.Key)
                    .Select(g => new ChartPoint(g.Key, Round(g.Sum(p => p.Avg) * 8 / 1e6), Round(g.Sum(p => p.Max) * 8 / 1e6)))];
                break;
        }

        return points.Count == 0 ? null : new Chart(title, unit, points, guide);

        Task<IReadOnlyList<SeriesPoint>> Series(string name, string? inst) =>
            context.Store.GetSeriesAsync(context.AgentId, name, inst, range, bucket, ct);

        static IReadOnlyList<ChartPoint> Points(IReadOnlyList<SeriesPoint> series) =>
            [.. series.Select(p => new ChartPoint(p.TimeUtc, Round(p.Avg), Round(p.Max)))];
    }

    private async Task<CheckOutput> RunCheckAsync(string check, CheckRequest request, CancellationToken ct)
    {
        var result = await toolbox.RunAsync(check, request, ct).ConfigureAwait(false);
        var data = result.Data is null ? default : JsonSerializer.SerializeToElement(result.Data, ToolboxJson.Options);
        return new CheckOutput(result.Check, result.Available, result.Reason, result.Summary, data, result.Notes);
    }

    /// <summary>The custom log sources the overview lists.</summary>
    private static List<string> Sources(CheckOutput overview) =>
        overview.Available && overview.Data.ValueKind == JsonValueKind.Object
            ? overview.Data.A("sources").Select(s => s.S("source")).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : [];

    /// <summary>Property names in check outputs whose values are names to hide when anonymising (SPEC §6.4).</summary>
    private static readonly Dictionary<string, string> s_nameProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        ["machineName"] = NameKinds.Server, ["serverName"] = NameKinds.Server, ["computer"] = NameKinds.Server,
        ["instance"] = NameKinds.Instance,
        ["site"] = NameKinds.Site, ["siteName"] = NameKinds.Site,
        ["host"] = NameKinds.Host, ["hostName"] = NameKinds.Host, ["binding"] = NameKinds.Host,
        ["database"] = NameKinds.Database, ["databaseName"] = NameKinds.Database,
        ["table"] = NameKinds.Table, ["tableName"] = NameKinds.Table, ["objectName"] = NameKinds.Table,
        ["index"] = NameKinds.Index, ["indexName"] = NameKinds.Index,
        ["user"] = NameKinds.User, ["userName"] = NameKinds.User, ["login"] = NameKinds.User, ["owner"] = NameKinds.User,
    };

    /// <summary>Every table and index of the latest index snapshots: SQL text in the report can name any of them.</summary>
    private async Task<IReadOnlyList<NamedEntity>> SchemaNamesAsync(CancellationToken ct)
    {
        var found = new HashSet<NamedEntity>();
        foreach (var instance in await context.SqlInstancesAsync(ct).ConfigureAwait(false))
        {
            var snapshots = await context.Store.GetLatestSqlSnapshotsPerDatabaseAsync(context.AgentId, BatchKinds.SqlIndexes, instance,
                ContractsJsonContext.Default.SqlIndexesPayload, ct).ConfigureAwait(false);
            foreach (var db in snapshots)
            {
                Add(found, NameKinds.Database, db.Database);
                foreach (var ix in db.Indexes)
                {
                    Add(found, NameKinds.Table, ix.Table);
                    Add(found, NameKinds.Index, ix.Name);
                }
            }
        }

        return [.. found];
    }

    /// <summary>The server, instance, site, host, database, table, index and user names seen in the outputs.</summary>
    internal static IReadOnlyList<NamedEntity> Names(IEnumerable<CheckOutput> checks, string? machineName)
    {
        var found = new HashSet<NamedEntity>();
        if (!string.IsNullOrWhiteSpace(machineName))
        {
            found.Add(new NamedEntity(NameKinds.Server, machineName));
        }

        foreach (var output in checks.Where(c => c.Available && c.Data.ValueKind == JsonValueKind.Object))
        {
            Walk(output.Data, found);
            foreach (var site in output.Name == "iis_config" ? output.Data.A("sites") : [])
            {
                Add(found, NameKinds.Site, site.S("name"));
                foreach (var b in site.A("bindings"))
                {
                    Add(found, NameKinds.Host, b.S("bindingInformation")?.Split(':')[^1]);
                }
            }

            foreach (var db in output.Name == "sql_config" ? output.Data.A("instances").SelectMany(i => i.A("databases")) : [])
            {
                Add(found, NameKinds.Database, db.S("name"));
            }
        }

        return [.. found.OrderBy(n => n.Kind, StringComparer.Ordinal).ThenBy(n => n.Name, StringComparer.OrdinalIgnoreCase)];
    }

    private static void Walk(JsonElement e, HashSet<NamedEntity> found)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var p in e.EnumerateObject())
                {
                    if (p.Value.ValueKind == JsonValueKind.String && s_nameProperties.TryGetValue(p.Name, out var kind))
                    {
                        Add(found, kind, p.Value.GetString());
                    }
                    else if (p.Value.ValueKind == JsonValueKind.Array && p.Name is "names" or "presentIn" or "missingIn" or "databases")
                    {
                        foreach (var item in p.Value.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.String))
                        {
                            Add(found, p.Name == "names" ? NameKinds.Index : NameKinds.Database, item.GetString());
                        }
                    }
                    else
                    {
                        Walk(p.Value, found);
                    }
                }

                break;
            case JsonValueKind.String:
                found.UnionWith(SqlNames.Find(e.GetString()));
                break;
            case JsonValueKind.Array:
                foreach (var item in e.EnumerateArray())
                {
                    Walk(item, found);
                }

                break;
        }
    }

    private static void Add(HashSet<NamedEntity> found, string kind, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        var name = value.Trim();
        found.Add(new NamedEntity(kind, name));

        // "dbo.Orders" / "[dbo].[Orders]": the last part is the name that also appears on its own.
        if (kind is NameKinds.Table or NameKinds.Index && name.LastIndexOf('.') is var dot and > 0 && dot < name.Length - 1)
        {
            found.Add(new NamedEntity(kind, name[(dot + 1)..].Trim('[', ']')));
        }
    }

    private static string NewId(DateTime now) =>
        string.Create(CultureInfo.InvariantCulture, $"{now:yyyyMMdd-HHmmss}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(2))}");

    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;

    private static double Round(double value) => Math.Round(value, 2);

    [LoggerMessage(Level = LogLevel.Information, Message = "Health check {Id} ({Trigger}) finished: {Findings} finding(s) in {Seconds:0.0} s.")]
    private static partial void LogDone(ILogger logger, string id, string trigger, int findings, double seconds);
}
