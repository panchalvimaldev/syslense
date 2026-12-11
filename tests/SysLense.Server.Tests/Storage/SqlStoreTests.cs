using SysLense.Contracts;
using SysLense.Contracts.Api;
using SysLense.Contracts.Payloads;
using SysLense.Core.Timeline;
using SysLense.Server.Dashboard;
using SysLense.Server.Storage;
using SysLense.Server.Tests.Support;
using static SysLense.Server.Tests.Support.TestData;

namespace SysLense.Server.Tests.Storage;

/// <summary>SQL Server batches through ingest into DuckDB and back out through the SQL queries.</summary>
public sealed class SqlStoreTests : IDisposable
{
    private const string AgentId = "0123456789abcdef0123456789abcdef";
    internal static readonly DateTime T0 = new(2025, 11, 26, 1, 0, 0, DateTimeKind.Utc);
    private static readonly TimeRange Window = new(T0.AddHours(-2), T0.AddHours(2));
    private readonly TempDirectory _dir = new();
    private readonly DuckDbStore _store;
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    public SqlStoreTests() => _store = Store(_dir);

    public void Dispose()
    {
        _store.Dispose();
        _dir.Dispose();
    }

    internal static SqlIndexInfo Ix(string table, int id, string? name, string keys, long reads, long updates = 5, string type = "NONCLUSTERED") =>
        new("dbo", table, id, name, type, false, false, false, null, keys, null, 1000, 64, reads, 0, 0, updates, null, null);

    /// <summary>One batch of every SQL kind.</summary>
    internal static BatchItem[] AllKinds(DateTime t0) =>
    [
        Metrics(1, Point(MetricNames.SqlPageLifeExpectancyS, "SQL1", t0, 3000), Point(MetricNames.SqlBatchRequestsPerSec, "SQL1", t0, 150),
            Point(MetricNames.SqlTotalServerMemoryBytes, "SQL1", t0, 4.0 * (1L << 30)), Point(MetricNames.SqlTargetServerMemoryBytes, "SQL1", t0, 6.0 * (1L << 30))) with { Kind = BatchKinds.SqlCounters },
        Item(2, BatchKinds.SqlWaits, new SqlWaitsPayload("SQL1", t0, t0.AddMinutes(1), [new("PAGEIOLATCH_SH", 900, 10, 30), new("LCK_M_X", 300, 0, 2)]),
            ContractsJsonContext.Default.SqlWaitsPayload),
        Item(3, BatchKinds.SqlWaits, new SqlWaitsPayload("SQL1", t0.AddMinutes(1), t0.AddMinutes(2), [new("PAGEIOLATCH_SH", 100, 0, 5)]),
            ContractsJsonContext.Default.SqlWaitsPayload),
        Item(4, BatchKinds.SqlRequests, new SqlRequestsPayload("SQL1",
        [
            new(t0, 51, "Shop", "suspended", "UPDATE", "LCK_M_X", 4000, 52, false, 1, 4100, 3, 0, 1, null, "0xA", "UPDATE dbo.Orders SET Total = ? WHERE Id = ?", "abcd", null, "web01", "Shop", "app", 1),
            new(t0, 52, "Shop", "sleeping", null, null, 0, null, true, 5, 90000, 10, 2, null, null, null, "BEGIN TRAN", "ef01", null, "batch01", "Importer", "imp", 1),
            new(t0, 60, "Shop", "running", "SELECT", null, 0, null, false, 30000, 45000, 9000000, 0, 8, 102400, "0xB", "SELECT * FROM dbo.Orders", "aa11", null, "rpt", "Reports", "rpt", 0),
        ]), ContractsJsonContext.Default.SqlRequestsPayload),
        Item(5, BatchKinds.SqlQueries, new SqlQueriesPayload("SQL1", t0, t0.AddHours(1), SqlQuerySources.PlanCache,
        [
            new("Shop", "0xQ1", null, "SELECT * FROM dbo.Orders WHERE CustomerId = ?", null, 100, 5000, 9000, 400, 1_000_000, 10, 0, null),
            new("Shop", "0xQ2", null, "SELECT ? ", null, 10000, 100, 200, 5, 10, 0, 0, null),
        ]), ContractsJsonContext.Default.SqlQueriesPayload),
        Item(6, BatchKinds.SqlQueries, new SqlQueriesPayload("SQL1", t0.AddHours(-1), t0, SqlQuerySources.QueryStore,
            [new("Shop", "0xQ1", "0xP", "SELECT * FROM dbo.Orders WHERE CustomerId = ?", null, 50, 2500, 4000, 300, 500_000, 0, 0, 7)]),
            ContractsJsonContext.Default.SqlQueriesPayload),
        Item(7, BatchKinds.SqlJobHistory, new SqlJobHistoryPayload("SQL1",
        [
            new(10, "j1", "Nightly Recalc", 1, "Run", t0.AddMinutes(-30), 60, "Failed", 50000, 16, "Step failed"),
            new(11, "j1", "Nightly Recalc", 0, "(Job outcome)", t0.AddMinutes(-30), 61, "Failed", 0, 0, "The job failed."),
            new(12, "j2", "Backup", 1, "Full", t0.AddMinutes(-20), 600, "Succeeded", null, null, "ok"),
        ]), ContractsJsonContext.Default.SqlJobHistoryPayload),
        Item(8, BatchKinds.SqlBackups, new SqlBackupsPayload("SQL1",
        [
            new(1, "Shop", "Full", t0.AddDays(-1), t0.AddDays(-1).AddMinutes(10), 1_000_000, 300_000, false, false, "Disk", "FULL"),
            new(2, "Shop", "Log", t0.AddMinutes(-15), t0.AddMinutes(-14), 10_000, null, false, false, "Disk", "FULL"),
            new(3, "Shop", "Full", t0.AddMinutes(-5), t0.AddMinutes(-4), 2_000_000, null, true, false, "Disk", "FULL"),
        ]), ContractsJsonContext.Default.SqlBackupsPayload),
        Item(9, BatchKinds.SqlErrorLog, new SqlErrorLogPayload("SQL1",
            [new(t0.AddMinutes(-3), "spid9s", SqlErrorLogCategories.Io, null, null, "I/O requests taking longer than 15 seconds")]),
            ContractsJsonContext.Default.SqlErrorLogPayload),
        Item(10, BatchKinds.SqlStatus, new SqlStatusPayload(t0,
        [
            new("SQL1", "tcp:127.0.0.1,1433", true, true, "Windows", @"NT SERVICE\SysLenseAgent", "15.0.2000.5", null, [], []),
            new("SQLEXPRESS", "", false, false, "Windows", null, null, "Only shared memory is enabled.", [], []),
        ]), ContractsJsonContext.Default.SqlStatusPayload),
        Item(11, BatchKinds.SqlMemory, new SqlMemoryPayload("SQL1", t0, int.MaxValue, 0, 4_000_000, 6_000_000, null, null, false, 8_000_000, 1_000_000,
            "Available physical memory is high", [new("MEMORYCLERK_SQLBUFFERPOOL", 3_000_000)]), ContractsJsonContext.Default.SqlMemoryPayload),
        Item(12, BatchKinds.SqlConfig, new SqlConfigPayload("SQL1", t0, "SRV", "15.0.2000.5", "RTM", null, "Standard", 15, t0.AddDays(-3), 8, 16_000_000,
            null, false, false, [new("max degree of parallelism", 0, 0)],
            [
                new(5, "Shop", "ONLINE", "FULL", 150, false, false, false, false, "CHECKSUM", "OFF", t0.AddYears(-1), []),
                new(6, "Shop2", "ONLINE", "FULL", 150, false, false, false, false, "CHECKSUM", "READ_WRITE", t0.AddYears(-1), []),
            ], 4), ContractsJsonContext.Default.SqlConfigPayload),
        Item(13, BatchKinds.SqlJobs, new SqlJobsPayload("SQL1", t0, t0.AddDays(-30), 1000, []), ContractsJsonContext.Default.SqlJobsPayload),
        Item(14, BatchKinds.SqlIndexes, new SqlIndexesPayload("SQL1", "Shop", t0.AddDays(-1), t0.AddDays(-3),
            [Ix("Orders", 0, null, "", 0, type: "HEAP"), Ix("Orders", 2, "Temp_Test1", "CustomerId", 5000), Ix("Orders", 3, "IX_Unused", "Note", 0, 900)], []),
            ContractsJsonContext.Default.SqlIndexesPayload),
        Item(15, BatchKinds.SqlIndexes, new SqlIndexesPayload("SQL1", "Shop", t0, t0.AddDays(-3),
            [Ix("Orders", 0, null, "", 0, type: "HEAP"), Ix("Orders", 2, "Temp_Test1", "CustomerId", 6000), Ix("Orders", 3, "IX_Unused", "Note", 0, 900)], []),
            ContractsJsonContext.Default.SqlIndexesPayload),
        Item(16, BatchKinds.SqlIndexes, new SqlIndexesPayload("SQL1", "Shop2", t0, t0.AddDays(-3), [Ix("Orders", 0, null, "", 0, type: "HEAP")], []),
            ContractsJsonContext.Default.SqlIndexesPayload),
        Item(17, BatchKinds.SqlFragmentation, new SqlFragmentationPayload("SQL1", "Shop", t0,
            [new("dbo", "Orders", 2, "Temp_Test1", 1, "LIMITED", 45, 5000, null, null), new("dbo", "Orders", 0, null, 1, "DETAILED", 0, 800, 10000, 0)]),
            ContractsJsonContext.Default.SqlFragmentationPayload),
    ];

    [Fact]
    public async Task EverySqlKind_IsIngestedIntoATable()
    {
        var items = AllKinds(T0);
        var result = await _store.IngestPageAsync(AgentId, Page(items), T0, _ct);

        result.Ingested.Should().Be(items.Length);
        result.Unknown.Should().Be(0);
        result.Invalid.Should().Be(0);
    }

    [Fact]
    public async Task Queries_AnswerTheSqlPage()
    {
        await _store.IngestPageAsync(AgentId, Page(AllKinds(T0)), T0, _ct);

        var waits = await _store.GetSqlWaitTotalsAsync(AgentId, "SQL1", Window, 10, _ct);
        waits[0].Should().Be(new SqlWaitTotal("PAGEIOLATCH_SH", 1000, 10, 35));

        var cpu = await _store.GetSqlTopQueriesAsync(AgentId, "SQL1", Window, SqlQueryOrder.Cpu, 10, _ct);
        cpu.Select(q => (q.Source, q.QueryHash)).Should().Equal(("plancache", "0xQ1"), ("querystore", "0xQ1"), ("plancache", "0xQ2"));
        (await _store.GetSqlTopQueriesAsync(AgentId, "SQL1", Window, SqlQueryOrder.Executions, 1, _ct)).Single().QueryHash.Should().Be("0xQ2");

        var blocking = await _store.GetSqlRequestsAsync(AgentId, "SQL1", Window, blocking: true, 10, _ct);
        blocking.Select(r => r.Sample.SessionId).Should().BeEquivalentTo([51, 52]);
        (await _store.GetSqlRequestsAsync(AgentId, "SQL1", Window, blocking: false, 1, _ct)).Single().Sample.SessionId.Should().Be(52);

        var runs = await _store.GetSqlJobRunsAsync(AgentId, "SQL1", Window, 10, _ct);
        runs.Select(r => r.Run.HistoryId).Should().Equal([11L, 10L], "job outcomes and failed steps only, newest first");

        var backups = (await _store.GetSqlBackupSummaryAsync(AgentId, "SQL1", _ct)).Single();
        backups.LastFullUtc.Should().Be(T0.AddDays(-1).AddMinutes(10), "copy-only backups do not count as the last full");
        backups.LastFullBytes.Should().Be(1_000_000);
        backups.LastLogUtc.Should().Be(T0.AddMinutes(-14));
        backups.LastDiffUtc.Should().BeNull();

        (await _store.GetSqlErrorLogAsync(AgentId, "SQL1", Window, 10, _ct)).Single().Entry.Category.Should().Be("io");

        var status = await _store.GetLatestSqlStatusAsync(AgentId, _ct);
        status!.Instances.Should().HaveCount(2);
        var indexes = await _store.GetLatestSqlSnapshotsPerDatabaseAsync(AgentId, BatchKinds.SqlIndexes, "SQL1", ContractsJsonContext.Default.SqlIndexesPayload, _ct);
        indexes.Select(i => (i.Database, i.TimestampUtc)).Should().Equal(("Shop", T0), ("Shop2", T0));
        indexes[0].Indexes.Single(i => i.IndexId == 2).UserSeeks.Should().Be(6000, "the latest snapshot per database wins");
    }

    [Fact]
    public async Task Retention_KeepsQueryStatsForTheirOwnPeriod()
    {
        await _store.IngestPageAsync(AgentId, Page(AllKinds(T0)), T0, _ct);

        await _store.ApplyRetentionAsync(T0.AddDays(40), metricsDays: 396, rawSamplesDays: 30, unknownDays: 90, queryStatsDays: 90, _ct);
        (await _store.GetSqlRequestsAsync(AgentId, "SQL1", Window, false, 10, _ct)).Should().BeEmpty("request samples are raw data");
        (await _store.GetSqlTopQueriesAsync(AgentId, "SQL1", Window, SqlQueryOrder.Cpu, 10, _ct)).Should().NotBeEmpty();
        (await _store.GetSqlWaitTotalsAsync(AgentId, "SQL1", Window, 10, _ct)).Should().NotBeEmpty();
        (await _store.GetLatestSqlStatusAsync(AgentId, _ct)).Should().BeNull("status snapshots follow the raw retention");
        (await _store.GetLatestSqlSnapshotAsync(AgentId, BatchKinds.SqlConfig, "SQL1", null, ContractsJsonContext.Default.SqlConfigPayload, _ct))
            .Should().NotBeNull();

        await _store.ApplyRetentionAsync(T0.AddDays(100), metricsDays: 396, rawSamplesDays: 30, unknownDays: 90, queryStatsDays: 90, _ct);
        (await _store.GetSqlTopQueriesAsync(AgentId, "SQL1", Window, SqlQueryOrder.Cpu, 10, _ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task CommandLog_IsIngested_AndFollowsTheMetricsRetention()
    {
        await _store.IngestPageAsync(AgentId, Page(Item(1, BatchKinds.SqlCommandLog, new SqlCommandLogPayload("SQL1", "master",
            [new(1, "Shop", "dbo", "Orders", "IX_A", "ALTER_INDEX", "REBUILD", T0, T0.AddMinutes(3), 0, null, 100, 31.5)]),
            ContractsJsonContext.Default.SqlCommandLogPayload)), T0, _ct);
        (await _store.CountAsync("sql_commandlog", AgentId, _ct)).Should().Be(1);

        await _store.ApplyRetentionAsync(T0.AddDays(40), metricsDays: 396, rawSamplesDays: 30, unknownDays: 90, queryStatsDays: 90, _ct);
        (await _store.CountAsync("sql_commandlog", AgentId, _ct)).Should().Be(1, "maintenance history is kept like job history");

        await _store.ApplyRetentionAsync(T0.AddDays(400), metricsDays: 396, rawSamplesDays: 30, unknownDays: 90, queryStatsDays: 90, _ct);
        (await _store.CountAsync("sql_commandlog", AgentId, _ct)).Should().Be(0);
    }

    [Fact]
    public void IndexSummary_CountsUnusedNonclusteredIndexes()
    {
        var s = DashboardQueries.Summarize(new SqlIndexesPayload("SQL1", "Shop", T0, T0,
            [Ix("Orders", 0, null, "", 0, type: "HEAP"), Ix("Orders", 2, "A", "X", 5), Ix("Orders", 3, "B", "Y", 0, 100), Ix("Orders", 4, "C", "Z", 0, 0)], []));

        (s.Indexes, s.Heaps, s.UnusedNonclustered).Should().Be((3, 1, 1));
    }
}
