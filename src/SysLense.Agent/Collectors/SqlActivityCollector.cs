using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Options;
using SysLense.Agent.Collection;
using SysLense.Agent.Configuration;
using SysLense.Agent.Sql;
using SysLense.Agent.Storage;
using SysLense.Contracts;
using SysLense.Contracts.Payloads;

namespace SysLense.Agent.Collectors;

/// <summary>
/// SQL Server activity (SPEC §5.3), every 15 s per instance: performance counters (per-minute metrics), wait deltas
/// (per minute), long-running/blocked/blocking requests, memory (every few minutes), query statistics (hourly: plan cache
/// deltas, plus Query Store for databases where it is on), new error log entries (local instances) and instance status.
/// An instance that cannot be reached is reported in the status and skipped; it never stops the others.
/// </summary>
internal sealed class SqlActivityCollector(SqlInstanceRegistry registry, ISqlReader reader, IBatchStore store, IOptions<AgentOptions> options) : Collector
{
    internal const int PlanCacheRows = 5000;
    internal const int MaxRequestsPerSample = 200;
    internal static readonly TimeSpan ErrorLogBackfill = TimeSpan.FromHours(24);
    internal static readonly TimeSpan StatusInterval = TimeSpan.FromHours(1);

    internal static string QueryStoreStateKey(string instance) => $"sql.{instance}.querystore.to";

    internal static string ErrorLogStateKey(string instance) => $"sql.{instance}.errorlog";

    private readonly MinuteAggregator _counters = new();
    private readonly Dictionary<string, InstanceState> _instances = new(StringComparer.OrdinalIgnoreCase);
    private string? _lastStatus;
    private DateTime _lastStatusUtc;

    private SqlCollectorOptions O => options.Value.Collectors.Sql;

    public override string Name => "sql.activity";

    public override TimeSpan Interval => TimeSpan.FromSeconds(O.IntervalSeconds);

    public override bool Enabled => O.Enabled;

    public override async Task CollectAsync(CollectorContext context, CancellationToken cancellationToken)
    {
        var now = context.NowUtc;
        var batches = new List<PendingBatch>();
        var state = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var target in registry.Targets(now))
        {
            var probe = await registry.ProbeAsync(target, now, cancellationToken).ConfigureAwait(false);
            if (probe is null)
            {
                continue;
            }

            if (!_instances.TryGetValue(target.Name, out var s))
            {
                _instances[target.Name] = s = new InstanceState();
            }

            try
            {
                await CollectInstanceAsync(target, probe, s, context, batches, state, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (SqlInstanceRegistry.IsSqlFailure(ex) && !cancellationToken.IsCancellationRequested)
            {
                registry.ReportFailure(target, now, ex);
                context.ReportDegraded($"{target.Name}: {SqlInstanceRegistry.Describe(ex)}");
            }
        }

        var points = _counters.FlushCompleted(now);
        if (points.Count > 0)
        {
            batches.Add(Pending(BatchKinds.SqlCounters, now, new MetricsPayload(points), ContractsJsonContext.Default.MetricsPayload));
        }

        AddStatus(now, batches);
        await store.CommitAsync(batches, state, cancellationToken).ConfigureAwait(false);
    }

    public override async Task FlushAsync(CollectorContext context, CancellationToken cancellationToken)
    {
        var batches = new List<PendingBatch>();
        var points = _counters.FlushAll();
        if (points.Count > 0)
        {
            batches.Add(Pending(BatchKinds.SqlCounters, context.NowUtc, new MetricsPayload(points), ContractsJsonContext.Default.MetricsPayload));
        }

        foreach (var (name, s) in _instances)
        {
            AddRequests(name, s, batches, context.NowUtc);
        }

        await store.CommitAsync(batches, new Dictionary<string, string>(), cancellationToken).ConfigureAwait(false);
    }

    private async Task CollectInstanceAsync(SqlInstanceTarget target, SqlProbe probe, InstanceState s, CollectorContext context,
        List<PendingBatch> batches, Dictionary<string, string> state, CancellationToken cancellationToken)
    {
        var now = context.NowUtc;
        var o = O;
        if (s.StartUtc != probe.StartTimeUtc)
        {
            // SQL Server restarted (or first contact): cumulative DMVs start over.
            s.Reset(probe.StartTimeUtc);
        }

        if (!probe.ViewServerState)
        {
            context.ReportDegraded($"{target.Name}: VIEW SERVER STATE is not granted; counters, waits, requests, memory and query statistics are skipped.");
        }
        else
        {
            var counters = await reader.ReadCountersAsync(target, cancellationToken).ConfigureAwait(false);
            if (counters.Count == 0)
            {
                // LocalDB, or counters disabled/damaged on the server (lodctr): the rest still works.
                context.ReportDegraded($"{target.Name}: sys.dm_os_performance_counters is empty; SQL counter metrics are unavailable.");
            }

            foreach (var (metric, value) in s.Counters.Sample(counters, now))
            {
                _counters.Add(metric, target.Name, now, value);
            }

            var waits = s.Waits.Update(target.Name, await reader.ReadWaitsAsync(target, cancellationToken).ConfigureAwait(false), now, TimeSpan.FromSeconds(59));
            if (waits is { Waits.Count: > 0 })
            {
                batches.Add(Pending(BatchKinds.SqlWaits, now, waits, ContractsJsonContext.Default.SqlWaitsPayload));
            }

            var requests = await reader.ReadRequestsAsync(target, o.LongRunningMs, cancellationToken).ConfigureAwait(false);
            s.Requests.AddRange(SqlMapping.ToSamples(requests.Take(MaxRequestsPerSample).ToList(), now));
            if (MinuteAggregator.FloorToMinute(now) != s.RequestsMinute)
            {
                AddRequests(target.Name, s, batches, now);
                s.RequestsMinute = MinuteAggregator.FloorToMinute(now);
            }

            if (Due(s.MemoryUtc, now, TimeSpan.FromMinutes(o.MemoryMinutes)))
            {
                var memory = await reader.ReadMemoryAsync(target, now, cancellationToken).ConfigureAwait(false);
                batches.Add(Pending(BatchKinds.SqlMemory, now, memory, ContractsJsonContext.Default.SqlMemoryPayload));
                s.MemoryUtc = now;
            }

            if (s.PlanCache.PreviousUtc is null || Due(s.PlanCache.PreviousUtc, now, TimeSpan.FromMinutes(o.QueryStatsMinutes)))
            {
                await CollectPlanCacheAsync(target, s, now, batches, cancellationToken).ConfigureAwait(false);
            }

            await CollectQueryStoreAsync(target, probe, s, context, batches, state, cancellationToken).ConfigureAwait(false);
        }

        if (Due(s.ErrorLogUtc, now, TimeSpan.FromMinutes(o.ErrorLogMinutes)))
        {
            await CollectErrorLogAsync(target, probe, s, context, batches, state, cancellationToken).ConfigureAwait(false);
            s.ErrorLogUtc = now;
        }
    }

    private async Task CollectPlanCacheAsync(SqlInstanceTarget target, InstanceState s, DateTime now, List<PendingBatch> batches,
        CancellationToken cancellationToken)
    {
        var from = s.PlanCache.PreviousUtc;
        var snapshot = await reader.ReadPlanCacheAsync(target, PlanCacheRows, cancellationToken).ConfigureAwait(false);
        var deltas = s.PlanCache.Update(snapshot.Rows, snapshot.ServerNow, now);
        if (deltas is null || from is null || deltas.Count == 0)
        {
            return;
        }

        var top = PlanCacheTracker.Top(deltas, O.TopQueries);
        var texts = await reader.ReadStatementTextsAsync(target, top.Select(d => d.Representative).ToList(), cancellationToken).ConfigureAwait(false);
        var payload = new SqlQueriesPayload(target.Name, from.Value, now, SqlQuerySources.PlanCache, SqlMapping.FromPlanCache(top, texts));
        batches.Add(Pending(BatchKinds.SqlQueries, now, payload, ContractsJsonContext.Default.SqlQueriesPayload));
    }

    /// <summary>Hourly: completed Query Store intervals since the last pull, for each database where Query Store is on.</summary>
    private async Task CollectQueryStoreAsync(SqlInstanceTarget target, SqlProbe probe, InstanceState s, CollectorContext context,
        List<PendingBatch> batches, Dictionary<string, string> state, CancellationToken cancellationToken)
    {
        var now = context.NowUtc;
        var to = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0, DateTimeKind.Utc);
        if (s.QueryStoreTo is null)
        {
            var saved = await store.GetStateAsync(QueryStoreStateKey(target.Name), cancellationToken).ConfigureAwait(false);
            s.QueryStoreTo = saved is not null && DateTime.TryParse(saved, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var t) ? t : to.AddHours(-1);
        }

        var from = s.QueryStoreTo.Value;
        if (to <= from)
        {
            return;
        }

        from = from < to.AddHours(-24) ? to.AddHours(-24) : from; // After a long outage, catch up one day at most.
        var o = O;
        var queries = new List<SqlQueryStat>();
        foreach (var db in probe.Databases.Where(d => d.QueryStoreOn && SqlMapping.IncludeDatabase(d, target.Options.IncludeDatabases,
            target.Options.ExcludeDatabases, false)))
        {
            try
            {
                var rows = await reader.ReadQueryStoreAsync(target, db.Name, from, to, o.TopQueries * 8, cancellationToken).ConfigureAwait(false);
                queries.AddRange(SqlMapping.FromQueryStore(db.Name, rows, o.TopQueries));
            }
            catch (Microsoft.Data.SqlClient.SqlException ex)
            {
                context.ReportDegraded($"{target.Name}/{db.Name}: Query Store not readable ({SqlInstanceRegistry.Describe(ex)}).");
            }
        }

        if (queries.Count > 0)
        {
            batches.Add(Pending(BatchKinds.SqlQueries, now, new SqlQueriesPayload(target.Name, from, to, SqlQuerySources.QueryStore, queries),
                ContractsJsonContext.Default.SqlQueriesPayload));
        }

        s.QueryStoreTo = to;
        state[QueryStoreStateKey(target.Name)] = to.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task CollectErrorLogAsync(SqlInstanceTarget target, SqlProbe probe, InstanceState s, CollectorContext context,
        List<PendingBatch> batches, Dictionary<string, string> state, CancellationToken cancellationToken)
    {
        if (!target.IsLocal || string.IsNullOrEmpty(probe.ErrorLogPath))
        {
            return; // Remote error logs would need xp_readerrorlog (securityadmin): not used (D-058).
        }

        if (!s.ErrorLogLoaded)
        {
            var json = await store.GetStateAsync(ErrorLogStateKey(target.Name), cancellationToken).ConfigureAwait(false);
            s.ErrorLog = json is null ? null : TryDeserialize(json);
            s.ErrorLogLoaded = true;
        }

        if (!File.Exists(probe.ErrorLogPath))
        {
            if (!s.ErrorLogMissingReported)
            {
                context.ReportDegraded($"{target.Name}: error log {probe.ErrorLogPath} not found or not accessible.");
                s.ErrorLogMissingReported = true;
            }

            return;
        }

        IReadOnlyList<ErrorLogLine> lines;
        ErrorLogTailState tail;
        try
        {
            (lines, tail) = SqlErrorLogTail.Read(probe.ErrorLogPath, s.ErrorLog);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            context.ReportDegraded($"{target.Name}: error log not readable ({ex.Message}).");
            return;
        }

        var clock = new ServerClock(true, probe.TzOffsetMinutes);
        var cutoff = context.NowUtc - ErrorLogBackfill;
        var entries = SqlErrorLogParser.Classify(lines, clock.ToUtc).Where(e => e.TimestampUtc >= cutoff).ToList();
        if (entries.Count > 0)
        {
            batches.Add(Pending(BatchKinds.SqlErrorLog, context.NowUtc, new SqlErrorLogPayload(target.Name, entries),
                ContractsJsonContext.Default.SqlErrorLogPayload));
        }

        s.ErrorLog = tail;
        state[ErrorLogStateKey(target.Name)] = JsonSerializer.Serialize(tail, SqlStateJsonContext.Default.ErrorLogTailState);
    }

    private void AddStatus(DateTime now, List<PendingBatch> batches)
    {
        var statuses = registry.Statuses(now);
        var payload = new SqlStatusPayload(now, statuses);
        var signature = JsonSerializer.Serialize(payload with { TimestampUtc = default }, ContractsJsonContext.Default.SqlStatusPayload);
        if (signature != _lastStatus || now - _lastStatusUtc >= StatusInterval)
        {
            batches.Add(Pending(BatchKinds.SqlStatus, now, payload, ContractsJsonContext.Default.SqlStatusPayload));
            _lastStatus = signature;
            _lastStatusUtc = now;
        }
    }

    private static void AddRequests(string instance, InstanceState s, List<PendingBatch> batches, DateTime now)
    {
        if (s.Requests.Count > 0)
        {
            batches.Add(Pending(BatchKinds.SqlRequests, now, new SqlRequestsPayload(instance, s.Requests.ToList()),
                ContractsJsonContext.Default.SqlRequestsPayload));
            s.Requests.Clear();
        }
    }

    private static ErrorLogTailState? TryDeserialize(string json)
    {
        try
        {
            return JsonSerializer.Deserialize(json, SqlStateJsonContext.Default.ErrorLogTailState);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool Due(DateTime? last, DateTime now, TimeSpan interval) => last is null || now - last.Value >= interval - TimeSpan.FromSeconds(1);

    internal static PendingBatch Pending<T>(string kind, DateTime nowUtc, T payload, JsonTypeInfo<T> type) =>
        new(kind, nowUtc, JsonSerializer.Serialize(payload, type));

    private sealed class InstanceState
    {
        public DateTime StartUtc { get; private set; } = DateTime.MinValue.AddTicks(1);
        public WaitStatsTracker Waits { get; private set; } = new();
        public SqlCounterSampler Counters { get; private set; } = new();
        public PlanCacheTracker PlanCache { get; private set; } = new();
        public List<SqlRequestSample> Requests { get; } = [];
        public DateTime RequestsMinute { get; set; }
        public DateTime? MemoryUtc { get; set; }
        public DateTime? ErrorLogUtc { get; set; }
        public DateTime? QueryStoreTo { get; set; }
        public ErrorLogTailState? ErrorLog { get; set; }
        public bool ErrorLogLoaded { get; set; }
        public bool ErrorLogMissingReported { get; set; }

        public void Reset(DateTime startUtc)
        {
            StartUtc = startUtc;
            Waits = new WaitStatsTracker();
            Counters = new SqlCounterSampler();
            PlanCache = new PlanCacheTracker();
        }
    }
}
