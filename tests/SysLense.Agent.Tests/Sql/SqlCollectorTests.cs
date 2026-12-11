using System.Text.Json;
using Microsoft.Data.SqlClient;
using SysLense.Agent.Collectors;
using SysLense.Agent.Configuration;
using SysLense.Agent.Sql;
using SysLense.Agent.Tests.Support;
using SysLense.Contracts;
using SysLense.Contracts.Payloads;

namespace SysLense.Agent.Tests.Sql;

/// <summary>In-memory SQL Server: counts calls and returns configurable rows.</summary>
internal sealed class FakeSqlReader : ISqlReader
{
    public static readonly DateTime Start = new(2025, 11, 20, 0, 0, 0, DateTimeKind.Utc);

    public Func<SqlInstanceTarget, SqlProbe> Probe { get; set; } = _ => DefaultProbe();
    public long BatchRequests { get; set; } = 1000;
    public long WaitMs { get; set; } = 100;
    public List<RawRequest> Requests { get; } = [];
    public List<PlanCacheRow> PlanCache { get; } = [];
    public List<SqlJobRun> JobRuns { get; } = [];
    public List<SqlBackup> Backups { get; } = [];
    public HashSet<string> FailingDatabases { get; } = new(StringComparer.Ordinal);
    public List<string> Calls { get; } = [];
    public List<(long Since, DateTime Min)> HistoryRequests { get; } = [];

    public static SqlProbe DefaultProbe(bool viewServerState = true) => new("15.0.2000.5", 15, @"NT SERVICE\SysLenseAgent", 60, Start, null,
        viewServerState, true, true, viewServerState ? [] : ["VIEW SERVER STATE"], ["Locked"],
        [new SqlDatabaseRef(1, "master", true, false), new SqlDatabaseRef(5, "Shop", false, true), new SqlDatabaseRef(6, "Shop2", false, false)]);

    public Task<SqlProbe> ProbeAsync(SqlInstanceTarget target, CancellationToken cancellationToken) => Task.FromResult(Probe(target));

    public Task<IReadOnlyList<WaitRow>> ReadWaitsAsync(SqlInstanceTarget target, CancellationToken cancellationToken)
    {
        Calls.Add("waits");
        IReadOnlyList<WaitRow> rows = [new("PAGEIOLATCH_SH", WaitMs / 10, WaitMs, 0)];
        return Task.FromResult(rows);
    }

    public Task<IReadOnlyList<CounterRow>> ReadCountersAsync(SqlInstanceTarget target, CancellationToken cancellationToken)
    {
        IReadOnlyList<CounterRow> rows =
        [
            new("Buffer Manager", "Page life expectancy", "", 3000, 65792),
            new("SQL Statistics", "Batch Requests/sec", "", BatchRequests, SqlCounterSampler.PerSecondType),
        ];
        return Task.FromResult(rows);
    }

    public Task<IReadOnlyList<RawRequest>> ReadRequestsAsync(SqlInstanceTarget target, int longRunningMs, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<RawRequest>>(Requests.ToList());

    public Task<SqlMemoryPayload> ReadMemoryAsync(SqlInstanceTarget target, DateTime nowUtc, CancellationToken cancellationToken)
    {
        Calls.Add("memory");
        return Task.FromResult(new SqlMemoryPayload(target.Name, nowUtc, 4096, 0, 1000, 2000, null, null, null, null, null, null, []));
    }

    public Task<PlanCacheSnapshot> ReadPlanCacheAsync(SqlInstanceTarget target, int maxRows, CancellationToken cancellationToken)
    {
        Calls.Add("plancache");
        return Task.FromResult(new PlanCacheSnapshot(new DateTime(2025, 11, 26, 2, 0, 0), PlanCache.ToList()));
    }

    public Task<IReadOnlyList<StatementText>> ReadStatementTextsAsync(SqlInstanceTarget target, IReadOnlyList<PlanCacheRow> rows,
        CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<StatementText>>(rows.Select(r => new StatementText(r.Key, "Shop", null, "SELECT * FROM t WHERE id = 1")).ToList());

    public Task<IReadOnlyList<QueryStoreRow>> ReadQueryStoreAsync(SqlInstanceTarget target, string database, DateTimeOffset fromUtc, DateTimeOffset toUtc,
        int maxRows, CancellationToken cancellationToken)
    {
        Calls.Add($"querystore:{database}:{fromUtc.UtcDateTime:HH}-{toUtc.UtcDateTime:HH}");
        return Task.FromResult<IReadOnlyList<QueryStoreRow>>([new("0xQS", null, 7, "SELECT 1", null, 3, 30, 30, 20, 9, 0, 0)]);
    }

    public Task<SqlConfigPayload> ReadConfigAsync(SqlInstanceTarget target, SqlProbe probe, ServerClock clock, DateTime nowUtc, CancellationToken cancellationToken)
    {
        Calls.Add("config");
        return Task.FromResult(new SqlConfigPayload(target.Name, nowUtc, "SRV", "15.0.2000.5", "RTM", null, "Developer", 15, Start, 4, 8_000_000,
            null, false, false, [], [], 1));
    }

    public Task<SqlJobsPayload> ReadJobsAsync(SqlInstanceTarget target, ServerClock clock, DateTime nowUtc, CancellationToken cancellationToken)
    {
        Calls.Add("jobs");
        return Task.FromResult(new SqlJobsPayload(target.Name, nowUtc, null, JobRuns.Count, []));
    }

    public Task<IReadOnlyList<SqlJobRun>> ReadJobHistoryAsync(SqlInstanceTarget target, ServerClock clock, long sinceId, DateTime minServerLocal,
        int maxRows, CancellationToken cancellationToken)
    {
        HistoryRequests.Add((sinceId, minServerLocal));
        return Task.FromResult<IReadOnlyList<SqlJobRun>>(JobRuns.Where(r => r.HistoryId > sinceId).ToList());
    }

    public Task<IReadOnlyList<SqlBackup>> ReadBackupsAsync(SqlInstanceTarget target, ServerClock clock, int tzOffsetMinutes, long sinceId,
        DateTime minServerLocal, int maxRows, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<SqlBackup>>(Backups.Where(b => b.BackupSetId > sinceId).ToList());

    public Task<SqlIndexesPayload> ReadIndexesAsync(SqlInstanceTarget target, ServerClock clock, string database, DateTime startUtc, DateTime nowUtc,
        CancellationToken cancellationToken)
    {
        Calls.Add("indexes:" + database);
        if (FailingDatabases.Contains(database))
        {
            throw MakeSqlException();
        }

        return Task.FromResult(new SqlIndexesPayload(target.Name, database, nowUtc, startUtc, [], []));
    }

    public Task<IReadOnlyList<SqlFragmentation>> ReadFragmentationAsync(SqlInstanceTarget target, string database, int minPages, int heapDetailedMaxPages,
        CancellationToken cancellationToken)
    {
        Calls.Add("fragmentation:" + database);
        return Task.FromResult<IReadOnlyList<SqlFragmentation>>([]);
    }

    /// <summary>What ReadCommandLogAsync returns per database (default: no table).</summary>
    public Dictionary<string, CommandLogRead> CommandLogs { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Task<CommandLogRead> ReadCommandLogAsync(SqlInstanceTarget target, ServerClock clock, string database, long sinceId, DateTime minServerLocal,
        int maxRows, CancellationToken cancellationToken)
    {
        Calls.Add($"commandlog:{database}:{sinceId}");
        return Task.FromResult(CommandLogs.GetValueOrDefault(database) ?? new CommandLogRead(CommandLogAccess.Missing, []));
    }

    /// <summary>A real SqlException: connecting to a named pipe that does not exist fails locally and quickly.</summary>
    internal static SqlException MakeSqlException()
    {
        SqlTarget.UseManagedNetworking();
        try
        {
            using var c = new SqlConnection(@"Data Source=np:\\.\pipe\syslense-tests-none\sql\query;Connect Timeout=1;Encrypt=Optional");
            c.Open();
        }
        catch (SqlException ex)
        {
            return ex;
        }

        throw new InvalidOperationException("Expected a connection failure.");
    }
}

public class SqlCollectorTests
{
    private static readonly DateTime T0 = new(2025, 11, 26, 1, 0, 5, DateTimeKind.Utc);

    private static (SqlInstanceRegistry Registry, FakeSqlReader Reader, FakeBatchStore Store, Microsoft.Extensions.Options.IOptions<AgentOptions> Options) Setup(
        params DiscoveredInstance[] discovered)
    {
        var options = TestOptions.Create(o =>
        {
            o.Collectors.Sql.Instances.Add(new SqlInstanceOptions { Name = "SQL1", Server = "tcp:127.0.0.1,1433" });
        });
        var reader = new FakeSqlReader();
        var registry = new SqlInstanceRegistry(reader, new SqlTargetTests.FakeDiscovery(discovered), options);
        return (registry, reader, new FakeBatchStore(), options);
    }

    private static T Payload<T>(FakeBatchStore store, string kind) =>
        (T)JsonSerializer.Deserialize(store.Batches.Last(b => b.Kind == kind).PayloadJson, typeof(T), ContractsJsonContext.Default)!;

    [Fact]
    public async Task Activity_ProducesCountersWaitsRequestsMemoryQueriesAndStatus()
    {
        var (registry, reader, store, options) = Setup(new DiscoveredInstance("SQLEXPRESS", null, "Only shared memory is enabled."));
        var c = new SqlActivityCollector(registry, reader, store, options);
        reader.Requests.Add(new RawRequest(51, "Shop", "running", "SELECT", null, 0, null, 10, 5000, 100, 0, 1, null, "0x01",
            "SELECT * FROM Orders WHERE Id = 42", null, "web01", "app", "user", 0));
        reader.PlanCache.Add(new PlanCacheRow("k", "0x01", 0, -1, "0xQ", null, new DateTime(2025, 11, 26, 1, 0, 0), 10, 10_000, 20_000, 5000, 100, 0, 0));

        await c.CollectAsync(new CollectorContext(T0), CancellationToken.None);

        store.Batches.Select(b => b.Kind).Should().Contain([BatchKinds.SqlRequests, BatchKinds.SqlMemory, BatchKinds.SqlStatus]);
        var status = Payload<SqlStatusPayload>(store, BatchKinds.SqlStatus);
        status.Instances.Should().HaveCount(2);
        status.Instances[0].Should().Match<SqlInstanceStatus>(s => s.Instance == "SQL1" && s.Connected && s.DatabasesWithoutAccess.Contains("Locked"));
        status.Instances[1].Should().Match<SqlInstanceStatus>(s => s.Instance == "SQLEXPRESS" && !s.Connected && !s.Configured && s.Error!.Contains("shared memory"));
        Payload<SqlRequestsPayload>(store, BatchKinds.SqlRequests).Requests.Single().StatementText.Should().Be("SELECT * FROM Orders WHERE Id = ?");
        reader.Calls.Should().Contain("querystore:Shop:00-01").And.NotContain(x => x.StartsWith("querystore:Shop2", StringComparison.Ordinal));
        store.State[SqlActivityCollector.QueryStoreStateKey("SQL1")].Should().StartWith("2025-11-26T01:00:00");

        // One minute later: waits and counters are complete; plan cache needs QueryStatsMinutes.
        reader.BatchRequests = 1600;
        reader.WaitMs = 400;
        await c.CollectAsync(new CollectorContext(T0.AddMinutes(1)), CancellationToken.None);

        Payload<SqlWaitsPayload>(store, BatchKinds.SqlWaits).Waits.Single().WaitMs.Should().Be(300);
        var counters = Payload<MetricsPayload>(store, BatchKinds.SqlCounters);
        counters.Points.Should().Contain(p => p.Metric == MetricNames.SqlPageLifeExpectancyS && p.Instance == "SQL1");
        store.Batches.Count(b => b.Kind == BatchKinds.SqlStatus).Should().Be(1, "status is only re-sent when it changes");
        store.Batches.Should().NotContain(b => b.Kind == BatchKinds.SqlQueries && b.PayloadJson.Contains("plancache", StringComparison.Ordinal));

        reader.PlanCache[0] = reader.PlanCache[0] with { Executions = 30, WorkerTimeUs = 50_000 };
        await c.CollectAsync(new CollectorContext(T0.AddMinutes(61)), CancellationToken.None);
        var queries = store.Batches.Where(b => b.Kind == BatchKinds.SqlQueries)
            .Select(b => JsonSerializer.Deserialize(b.PayloadJson, ContractsJsonContext.Default.SqlQueriesPayload)!).ToList();
        var plan = queries.Single(q => q.Source == SqlQuerySources.PlanCache);
        plan.Queries.Single().Should().Match<SqlQueryStat>(q => q.Executions == 20 && q.CpuMs == 40 && q.Text == "SELECT * FROM t WHERE id = ?");
        queries.Where(q => q.Source == SqlQuerySources.QueryStore).Should().HaveCount(2);
    }

    [Fact]
    public async Task Activity_WithoutViewServerState_ReportsDegraded_AndSkipsDmvs()
    {
        var (registry, reader, store, options) = Setup();
        reader.Probe = _ => FakeSqlReader.DefaultProbe(viewServerState: false);
        var context = new CollectorContext(T0);

        await new SqlActivityCollector(registry, reader, store, options).CollectAsync(context, CancellationToken.None);

        context.DegradedMessage.Should().Contain("VIEW SERVER STATE");
        reader.Calls.Should().NotContain("waits").And.NotContain("memory");
        Payload<SqlStatusPayload>(store, BatchKinds.SqlStatus).Instances[0].MissingPermissions.Should().Contain("VIEW SERVER STATE");
    }

    [Fact]
    public async Task Activity_UnreachableInstance_IsReportedInStatus_NotThrown()
    {
        var (registry, reader, store, options) = Setup();
        var error = FakeSqlReader.MakeSqlException();
        reader.Probe = _ => throw error;

        await new SqlActivityCollector(registry, reader, store, options).CollectAsync(new CollectorContext(T0), CancellationToken.None);

        var s = Payload<SqlStatusPayload>(store, BatchKinds.SqlStatus).Instances.Single();
        s.Connected.Should().BeFalse();
        s.Error.Should().StartWith("SQL error");
    }

    [Fact]
    public async Task Inventory_SendsConfigAndJobs_AndAdvancesCursors()
    {
        var (registry, reader, store, options) = Setup();
        var c = new SqlInventoryCollector(registry, reader, store, options);
        reader.JobRuns.Add(new SqlJobRun(10, "job", "Backup", 0, "(Job outcome)", T0, 5, "Succeeded", null, null, null));
        reader.Backups.Add(new SqlBackup(3, "Shop", "Full", T0, T0, 100, null, false, false, "Disk", "FULL"));

        await c.CollectAsync(new CollectorContext(T0), CancellationToken.None);

        store.Batches.Select(b => b.Kind).Should().Equal(BatchKinds.SqlConfig, BatchKinds.SqlJobs, BatchKinds.SqlJobHistory, BatchKinds.SqlBackups);
        store.State[SqlInventoryCollector.JobHistoryCursorKey("SQL1")].Should().Be("10");
        store.State[SqlInventoryCollector.BackupsCursorKey("SQL1")].Should().Be("3");
        reader.HistoryRequests[0].Should().Be((0L, T0.AddDays(-7).AddMinutes(60)));

        // Five minutes later: nothing new, jobs unchanged, config not due.
        await c.CollectAsync(new CollectorContext(T0.AddMinutes(5)), CancellationToken.None);
        store.Batches.Should().HaveCount(4);
        reader.HistoryRequests[1].Since.Should().Be(10);
        reader.Calls.Count(x => x == "config").Should().Be(1);
    }

    [Fact]
    public async Task Inventory_ReadsCommandLog_PerDatabase_FromItsCursor_AndReportsMissingPermission()
    {
        var (registry, reader, store, options) = Setup();
        var c = new SqlInventoryCollector(registry, reader, store, options);
        reader.CommandLogs["master"] = new CommandLogRead(CommandLogAccess.Readable,
        [
            new SqlMaintenanceCommand(7, "Shop", "dbo", "Orders", "IX_Orders_Customer", "ALTER_INDEX", "REBUILD", T0.AddMinutes(-30), T0.AddMinutes(-28), 0, null, 1200, 42.5),
            new SqlMaintenanceCommand(8, "Shop", "dbo", "Orders", null, "UPDATE_STATISTICS", null, T0.AddMinutes(-27), T0.AddMinutes(-26), null, null, null, null),
        ]);
        reader.CommandLogs["msdb"] = new CommandLogRead(CommandLogAccess.NoPermission, []);
        var context = new CollectorContext(T0);

        await c.CollectAsync(context, CancellationToken.None);

        var payload = Payload<SqlCommandLogPayload>(store, BatchKinds.SqlCommandLog);
        payload.Should().Match<SqlCommandLogPayload>(p => p.Instance == "SQL1" && p.Database == "master" && p.Commands.Count == 2);
        store.State[SqlInventoryCollector.CommandLogCursorKey("SQL1", "master")].Should().Be("8");
        store.State.Should().NotContainKey(SqlInventoryCollector.CommandLogCursorKey("SQL1", "msdb"));
        context.DegradedMessage.Should().Contain("CommandLog").And.Contain("[msdb]");
        reader.Calls.Should().Contain(["commandlog:master:0", "commandlog:msdb:0"]);

        // Read again on the backups cadence, from the saved cursor; the missing permission is reported once.
        var later = new CollectorContext(T0.AddMinutes(options.Value.Collectors.Sql.BackupsMinutes));
        await c.CollectAsync(later, CancellationToken.None);
        reader.Calls.Should().Contain("commandlog:master:8");
        later.DegradedMessage.Should().BeNull();
    }

    [Theory]
    [InlineData(2, 1, 5, true)]
    [InlineData(5, 1, 5, false)]
    [InlineData(23, 22, 4, true)]
    [InlineData(3, 22, 4, true)]
    [InlineData(12, 22, 4, false)]
    [InlineData(12, 0, 0, true)]
    public void OffPeakWindow(int hour, int start, int end, bool inside) => SqlIndexCollector.InWindow(hour, start, end).Should().Be(inside);

    [Fact]
    public async Task Indexes_RunOncePerDay_PerDatabase_SkippingFailures()
    {
        var (registry, reader, store, options) = Setup();
        options.Value.Collectors.Sql.FragmentationDay = DayOfWeek.Wednesday; // 2025-11-26 is a Wednesday.
        reader.FailingDatabases.Add("Shop");
        var c = new SqlIndexCollector(registry, reader, store, options, new UtcTime());
        var context = new CollectorContext(new DateTime(2025, 11, 26, 2, 0, 0, DateTimeKind.Utc));

        await c.CollectAsync(context, CancellationToken.None);
        await c.CollectAsync(new CollectorContext(new DateTime(2025, 11, 26, 2, 5, 0, DateTimeKind.Utc)), CancellationToken.None);

        reader.Calls.Should().Equal("indexes:Shop", "indexes:Shop2", "fragmentation:Shop", "fragmentation:Shop2");
        context.DegradedMessage.Should().Contain("SQL1/Shop: indexes skipped");
        store.Batches.Select(b => b.Kind).Should().Equal(BatchKinds.SqlIndexes, BatchKinds.SqlFragmentation, BatchKinds.SqlFragmentation);
        store.State[SqlIndexCollector.ProgressKey("SQL1", "indexes")].Should().Be("2025-11-26|1|Shop|Shop2");

        // Outside the window nothing runs; the next day it runs again.
        await c.CollectAsync(new CollectorContext(new DateTime(2025, 11, 26, 12, 0, 0, DateTimeKind.Utc)), CancellationToken.None);
        await c.CollectAsync(new CollectorContext(new DateTime(2025, 11, 27, 1, 0, 0, DateTimeKind.Utc)), CancellationToken.None);
        reader.Calls.Count(x => x.StartsWith("indexes", StringComparison.Ordinal)).Should().Be(4);
        reader.Calls.Count(x => x.StartsWith("fragmentation", StringComparison.Ordinal)).Should().Be(2);
    }

    private sealed class UtcTime : TimeProvider
    {
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }
}
