using SysLense.Contracts;
using SysLense.Contracts.Payloads;
using SysLense.Core.Iis;
using SysLense.Core.Sql;
using SysLense.Core.Timeline;
using SysLense.Server.Configuration;
using SysLense.Server.Storage;

namespace SysLense.Server.Dashboard;

/// <summary>A recommendation for one SQL Server instance.</summary>
internal sealed record SqlInstanceAdvice(string Instance, FixAdvice Advice);

/// <summary>Index overview of one database (from its latest daily snapshot).</summary>
/// <param name="UnusedNonclustered">Nonclustered indexes with no reads since SQL Server start but with writes.</param>
internal sealed record SqlIndexSummary(string Database, DateTime TimestampUtc, int Indexes, int Heaps, int UnusedNonclustered, int MissingSuggestions, long SizeKb);

/// <summary>Everything the SQL Server page shows for one instance.</summary>
internal sealed record SqlModel(
    AgentConfig Agent,
    TimeRange Range,
    TimeZoneInfo Zone,
    SqlStatusPayload? Status,
    string? Instance,
    SqlConfigPayload? Config,
    SqlMemoryPayload? Memory,
    FixAdvice? QueryStoreAdvice,
    IReadOnlyList<SqlWaitTotal> Waits,
    IReadOnlyList<SqlQuerySummary> TopQueries,
    IReadOnlyList<SqlRequestRow> Blocking,
    IReadOnlyList<SqlRequestRow> LongRunning,
    SqlJobsPayload? Jobs,
    IReadOnlyList<SqlJobRunRow> JobRuns,
    IReadOnlyList<SqlBackupSummary> Backups,
    IReadOnlyList<SqlErrorLogRow> ErrorLog,
    IReadOnlyList<SqlIndexSummary> Indexes,
    IReadOnlyList<IndexDifference> IndexDifferences,
    IReadOnlyList<SqlFragmentation> Fragmentation)
{
    public SqlInstanceStatus? InstanceStatus => Status?.Instances.FirstOrDefault(i => string.Equals(i.Instance, Instance, StringComparison.OrdinalIgnoreCase));
}

/// <summary>SQL Server read side (Phase 4).</summary>
internal sealed partial class DashboardQueries
{
    public const int SqlTopN = 25;

    public async Task<SqlModel?> GetSqlAsync(string agentId, string? instance, TimeRange range, SqlQueryOrder order, CancellationToken ct)
    {
        var agent = FindAgent(agentId);
        if (agent is null)
        {
            return null;
        }

        var state = await store.GetAgentStateAsync(agent.Id, ct).ConfigureAwait(false);
        var host = state?.TimeZoneId is null ? await store.GetLatestHostSnapshotAsync(agent.Id, ct).ConfigureAwait(false) : null;
        var zone = DisplayTimeZone.Resolve(state?.TimeZoneId ?? host?.TimeZoneId);
        var status = await store.GetLatestSqlStatusAsync(agent.Id, ct).ConfigureAwait(false);
        var name = status?.Instances.FirstOrDefault(i => string.Equals(i.Instance, instance, StringComparison.OrdinalIgnoreCase))?.Instance
            ?? status?.Instances.FirstOrDefault(i => i.Connected)?.Instance
            ?? (status is { Instances.Count: > 0 } ? status.Instances[0].Instance : null);
        if (name is null)
        {
            return new SqlModel(agent, range, zone, status, null, null, null, null, [], [], [], [], null, [], [], [], [], [], []);
        }

        var config = await store.GetLatestSqlSnapshotAsync(agent.Id, BatchKinds.SqlConfig, name, null, ContractsJsonContext.Default.SqlConfigPayload, ct)
            .ConfigureAwait(false);
        var indexes = await store.GetLatestSqlSnapshotsPerDatabaseAsync(agent.Id, BatchKinds.SqlIndexes, name, ContractsJsonContext.Default.SqlIndexesPayload, ct)
            .ConfigureAwait(false);
        var fragmentation = await store.GetLatestSqlSnapshotsPerDatabaseAsync(agent.Id, BatchKinds.SqlFragmentation, name,
            ContractsJsonContext.Default.SqlFragmentationPayload, ct).ConfigureAwait(false);

        return new SqlModel(agent, range, zone, status, name, config,
            await store.GetLatestSqlSnapshotAsync(agent.Id, BatchKinds.SqlMemory, name, null, ContractsJsonContext.Default.SqlMemoryPayload, ct).ConfigureAwait(false),
            config is null ? null : QueryStoreAdvice.ForInstance(config),
            await store.GetSqlWaitTotalsAsync(agent.Id, name, range, 15, ct).ConfigureAwait(false),
            await store.GetSqlTopQueriesAsync(agent.Id, name, range, order, SqlTopN, ct).ConfigureAwait(false),
            await store.GetSqlRequestsAsync(agent.Id, name, range, blocking: true, 50, ct).ConfigureAwait(false),
            await store.GetSqlRequestsAsync(agent.Id, name, range, blocking: false, 25, ct).ConfigureAwait(false),
            await store.GetLatestSqlSnapshotAsync(agent.Id, BatchKinds.SqlJobs, name, null, ContractsJsonContext.Default.SqlJobsPayload, ct).ConfigureAwait(false),
            await store.GetSqlJobRunsAsync(agent.Id, name, range, 50, ct).ConfigureAwait(false),
            await store.GetSqlBackupSummaryAsync(agent.Id, name, ct).ConfigureAwait(false),
            await store.GetSqlErrorLogAsync(agent.Id, name, range, 50, ct).ConfigureAwait(false),
            indexes.Select(Summarize).ToList(),
            IndexComparison.Compare(indexes),
            fragmentation.SelectMany(f => f.Rows.Select(r => (f.Database, r)))
                .Where(x => x.r.AvgFragmentationPct >= 30 || (x.r.ForwardedRecords ?? 0) > 0)
                .OrderByDescending(x => x.r.PageCount)
                .Take(SqlTopN)
                .Select(x => x.r with { Table = $"{x.Database}.{x.r.Schema}.{x.r.Table}" })
                .ToList());
    }

    /// <summary>SQL hints for the Overview card: Query Store advice and instances that cannot be read.</summary>
    internal async Task<(IReadOnlyList<SqlInstanceAdvice> Advice, IReadOnlyList<SqlInstanceStatus> Problems)> SqlHintsAsync(string agentId, CancellationToken ct)
    {
        var status = await store.GetLatestSqlStatusAsync(agentId, ct).ConfigureAwait(false);
        if (status is null)
        {
            return ([], []);
        }

        var advice = new List<SqlInstanceAdvice>();
        foreach (var i in status.Instances.Where(i => i.Connected))
        {
            var config = await store.GetLatestSqlSnapshotAsync(agentId, BatchKinds.SqlConfig, i.Instance, null, ContractsJsonContext.Default.SqlConfigPayload, ct)
                .ConfigureAwait(false);
            if (config is not null && QueryStoreAdvice.ForInstance(config) is { } a)
            {
                advice.Add(new SqlInstanceAdvice(i.Instance, a));
            }
        }

        return (advice, status.Instances.Where(i => !i.Connected || i.MissingPermissions.Count > 0).ToList());
    }

    /// <summary>Page life expectancy, batch requests and memory lanes for each SQL Server instance with counter data.</summary>
    private async Task<IReadOnlyList<ChartLane>> SqlLanesAsync(string agentId, TimeRange range, TimeSpan bucket, CancellationToken ct)
    {
        var status = await store.GetLatestSqlStatusAsync(agentId, ct).ConfigureAwait(false);
        if (status is null)
        {
            return [];
        }

        var ple = new List<ChartSeries>();
        var batches = new List<ChartSeries>();
        var memory = new List<ChartSeries>();
        var color = 0;
        foreach (var i in status.Instances)
        {
            Task<IReadOnlyList<SeriesPoint>> Q(string metric) => store.GetSeriesAsync(agentId, metric, i.Instance, range, bucket, ct);
            var p = await Q(MetricNames.SqlPageLifeExpectancyS).ConfigureAwait(false);
            var b = await Q(MetricNames.SqlBatchRequestsPerSec).ConfigureAwait(false);
            var total = await Q(MetricNames.SqlTotalServerMemoryBytes).ConfigureAwait(false);
            var target = await Q(MetricNames.SqlTargetServerMemoryBytes).ConfigureAwait(false);
            if (p.Count + b.Count + total.Count == 0)
            {
                continue;
            }

            var suffix = status.Instances.Count > 1 ? " " + i.Instance : string.Empty;
            ple.Add(new ChartSeries("PLE" + suffix, color, p, ShowBand: true));
            batches.Add(new ChartSeries("Batches" + suffix, color, b, ShowBand: true));
            memory.Add(new ChartSeries("Total" + suffix, color, total.Select(x => x.Map(v => v / (1L << 30))).ToList(), ShowBand: false));
            memory.Add(new ChartSeries("Target" + suffix, color + 1, target.Select(x => x.Map(v => v / (1L << 30))).ToList(), ShowBand: false));
            color = (color + 2) % 6;
        }

        return ple.Count == 0
            ? []
            :
            [
                new ChartLane("SQL page life expectancy", "s", ple, 300),
                new ChartLane("SQL batch requests", "req/s", batches, 1),
                new ChartLane("SQL Server memory (total vs target)", "GB", memory, 1),
            ];
    }

    internal static SqlIndexSummary Summarize(SqlIndexesPayload p) => new(
        p.Database,
        p.TimestampUtc,
        p.Indexes.Count(i => i.IndexId > 0),
        p.Indexes.Count(i => i.IndexId == 0),
        p.Indexes.Count(i => i.Type == "NONCLUSTERED" && !i.IsPrimaryKey && !i.IsUnique && i.UserSeeks + i.UserScans + i.UserLookups == 0 && i.UserUpdates > 0),
        p.MissingIndexes.Count,
        p.Indexes.Sum(i => i.SizeKb));
}
