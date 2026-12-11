using DuckDB.NET.Data;
using SysLense.Contracts;
using SysLense.Contracts.Payloads;
using SysLense.Core.Timeline;
using SysLense.Server.Storage;
using SysLense.Server.Tests.Support;
using static SysLense.Server.Tests.Support.TestData;

namespace SysLense.Server.Tests.Storage;

public sealed class DuckDbStoreTests : IDisposable
{
    private const string AgentId = "0123456789abcdef0123456789abcdef";
    private static readonly DateTime T0 = new(2025, 11, 25, 10, 0, 0, DateTimeKind.Utc);
    private readonly TempDirectory _dir = new();
    private readonly DuckDbStore _store;
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    public DuckDbStoreTests() => _store = Store(_dir);

    public void Dispose()
    {
        _store.Dispose();
        _dir.Dispose();
    }

    private static TimeRange Hour => new(T0, T0.AddHours(1));

    [Fact]
    public async Task IngestPage_StoresMetrics_AndAdvancesTheCursor()
    {
        var result = await _store.IngestPageAsync(AgentId, Page(
            Metrics(1, Point(MetricNames.CpuTotalPct, null, T0, 20, 10, 30)),
            Metrics(2, Point(MetricNames.CpuTotalPct, null, T0.AddMinutes(1), 40, 35, 60))), Now, _ct);

        result.Should().Be(new IngestResult(2, 0, 0, 0, 2));
        var state = await _store.GetAgentStateAsync(AgentId, _ct);
        state!.Cursor.Should().Be(2);
        state.BatchesIngested.Should().Be(2);

        var series = await _store.GetSeriesAsync(AgentId, MetricNames.CpuTotalPct, string.Empty, Hour, TimeSpan.FromMinutes(1), _ct);
        series.Should().Equal(new SeriesPoint(T0, 20, 10, 30), new SeriesPoint(T0.AddMinutes(1), 40, 35, 60));
    }

    [Fact]
    public async Task IngestPage_SkipsBatchesAtOrBelowTheCursor_SoRetriesNeverDuplicate()
    {
        var page = Page(Metrics(1, Point(MetricNames.CpuTotalPct, null, T0, 20)), Metrics(2, Point(MetricNames.CpuTotalPct, null, T0.AddMinutes(1), 30)));
        await _store.IngestPageAsync(AgentId, page, Now, _ct);

        var again = await _store.IngestPageAsync(AgentId, page, Now, _ct);

        again.Should().Be(new IngestResult(0, 2, 0, 0, 2));
        (await _store.CountAsync("metrics", AgentId, _ct)).Should().Be(2);
    }

    [Fact]
    public async Task Series_MergesSplitMinutes_WeightedBySampleCount()
    {
        // A minute flushed at agent shutdown (1 sample at 10%) plus the rest after restart (3 samples at 40%).
        await _store.IngestPageAsync(AgentId, Page(
            Metrics(1, Point(MetricNames.CpuTotalPct, null, T0, 10, samples: 1)),
            Metrics(2, Point(MetricNames.CpuTotalPct, null, T0, 40, 35, 45, samples: 3))), Now, _ct);

        var series = await _store.GetSeriesAsync(AgentId, MetricNames.CpuTotalPct, string.Empty, Hour, TimeSpan.FromMinutes(1), _ct);

        series.Should().ContainSingle().Which.Should().Be(new SeriesPoint(T0, 32.5, 10, 45));
    }

    [Fact]
    public async Task Series_WithNullInstance_SumsInstances_OtherwiseFiltersOne()
    {
        await _store.IngestPageAsync(AgentId, Page(Metrics(1,
            Point(MetricNames.NetBytesInPerSec, "Ethernet", T0, 1000),
            Point(MetricNames.NetBytesInPerSec, "Ethernet 2", T0, 500))), Now, _ct);

        var all = await _store.GetSeriesAsync(AgentId, MetricNames.NetBytesInPerSec, null, Hour, TimeSpan.FromMinutes(1), _ct);
        var one = await _store.GetSeriesAsync(AgentId, MetricNames.NetBytesInPerSec, "Ethernet 2", Hour, TimeSpan.FromMinutes(1), _ct);

        all.Single().Avg.Should().Be(1500);
        one.Single().Avg.Should().Be(500);
    }

    [Fact]
    public async Task Series_Buckets_AverageAverages_KeepExtremes_AndAlignToRoundTimes()
    {
        var points = Enumerable.Range(0, 10).Select(i => Point(MetricNames.CpuTotalPct, null, T0.AddMinutes(i), i * 10, (i * 10) - 5, (i * 10) + 5)).ToArray();
        await _store.IngestPageAsync(AgentId, Page(Metrics(1, points)), Now, _ct);

        var series = await _store.GetSeriesAsync(AgentId, MetricNames.CpuTotalPct, string.Empty, Hour, TimeSpan.FromMinutes(5), _ct);

        series.Should().Equal(new SeriesPoint(T0, 20, -5, 45), new SeriesPoint(T0.AddMinutes(5), 70, 45, 95));
    }

    [Fact]
    public async Task Series_ExcludesOtherAgentsAndOutOfRangeMinutes()
    {
        await _store.IngestPageAsync(AgentId, Page(Metrics(1,
            Point(MetricNames.CpuTotalPct, null, T0.AddMinutes(-1), 99),
            Point(MetricNames.CpuTotalPct, null, T0.AddHours(1), 99),
            Point(MetricNames.CpuTotalPct, null, T0, 5))), Now, _ct);
        await _store.IngestPageAsync("ffffffffffffffffffffffffffffffff", Page(Metrics(1, Point(MetricNames.CpuTotalPct, null, T0, 77))), Now, _ct);

        var series = await _store.GetSeriesAsync(AgentId, MetricNames.CpuTotalPct, string.Empty, Hour, TimeSpan.FromMinutes(1), _ct);

        series.Should().ContainSingle().Which.Avg.Should().Be(5);
    }

    [Fact]
    public async Task UnknownKinds_AreKeptRaw_AndStillAdvanceTheCursor()
    {
        var result = await _store.IngestPageAsync(AgentId, Page(Raw(1, "iis.log", """{"lines":3}""")), Now, _ct);

        result.Should().Be(new IngestResult(0, 0, 1, 0, 1));
        (await _store.CountAsync("raw_batches", AgentId, _ct)).Should().Be(1);
        (await _store.GetRecentEventsAsync(AgentId, 10, _ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task UnreadablePayloads_AreKeptRaw_AndReportedAsEvents()
    {
        var result = await _store.IngestPageAsync(AgentId, Page(
            Raw(1, BatchKinds.PerfCounters, """{"points":"not a list"}"""),
            Metrics(2, Point(MetricNames.CpuTotalPct, null, T0, 5))), Now, _ct);

        result.Should().Be(new IngestResult(1, 0, 0, 1, 2));
        (await _store.CountAsync("raw_batches", AgentId, _ct)).Should().Be(1);
        var e = (await _store.GetRecentEventsAsync(AgentId, 10, _ct)).Should().ContainSingle().Subject;
        e.Kind.Should().Be(IngestEventKinds.InvalidPayload);
        e.Detail.Should().Contain("Batch 1");
    }

    [Fact]
    public async Task ProcessesDiskSpaceAndHostSnapshots_AreStored_AndQueryable()
    {
        var sample = new ProcessSample(42, "w3wp", "DefaultAppPool", 12.5, 300 << 20, 350 << 20);
        await _store.IngestPageAsync(AgentId, Page(
            Item(1, BatchKinds.PerfProcesses, new ProcessesPayload(T0, 60, [sample], [sample], new AgentFootprint(0.3, 20 << 20, 60 << 20)),
                ContractsJsonContext.Default.ProcessesPayload),
            Item(2, BatchKinds.PerfDiskSpace, new DiskSpacePayload(T0, [new VolumeSpace("C:\\", "System", "NTFS", 100L << 30, 10L << 30)]),
                ContractsJsonContext.Default.DiskSpacePayload),
            Item(3, BatchKinds.HostSnapshot, Host(T0.AddMinutes(-5)), ContractsJsonContext.Default.HostSnapshotPayload),
            Item(4, BatchKinds.HostSnapshot, Host(T0, ramBytes: 32L << 30), ContractsJsonContext.Default.HostSnapshotPayload)), Now, _ct);

        (await _store.CountAsync("process_samples", AgentId, _ct)).Should().Be(2);
        (await _store.CountAsync("agent_footprint", AgentId, _ct)).Should().Be(1);
        (await _store.GetLatestDiskSpaceAsync(AgentId, _ct)).Should().ContainSingle().Which.FreeBytes.Should().Be(10L << 30);
        (await _store.GetLatestHostSnapshotAsync(AgentId, _ct))!.TotalPhysicalMemoryBytes.Should().Be(32L << 30);
    }

    [Fact]
    public async Task AttemptsAndHealth_UpdateTheAgentState()
    {
        await _store.RecordAttemptAsync(AgentId, Now, "Connection refused", _ct);
        await _store.RecordAttemptAsync(AgentId, Now.AddMinutes(1), "Connection refused", _ct);
        var failed = await _store.GetAgentStateAsync(AgentId, _ct);
        failed!.ConsecutiveFailures.Should().Be(2);
        failed.LastSuccessUtc.Should().BeNull();

        await _store.RecordAttemptAsync(AgentId, Now.AddMinutes(2), null, _ct);
        var ok = await _store.GetAgentStateAsync(AgentId, _ct);
        ok!.ConsecutiveFailures.Should().Be(0);
        ok.LastError.Should().BeNull();
        ok.LastSuccessUtc.Should().Be(Now.AddMinutes(2));
    }

    [Fact]
    public async Task ResetCursor_StartsOver_AndRecordsWhy()
    {
        await _store.IngestPageAsync(AgentId, Page(Metrics(7, Point(MetricNames.CpuTotalPct, null, T0, 5))), Now, _ct);

        await _store.ResetCursorAsync(AgentId, new IngestEvent(AgentId, Now, IngestEventKinds.AgentReset, "recreated"), _ct);

        (await _store.GetAgentStateAsync(AgentId, _ct))!.Cursor.Should().Be(0);
        (await _store.GetRecentEventsAsync(AgentId, 5, _ct)).Should().ContainSingle(e => e.Kind == IngestEventKinds.AgentReset);
    }

    [Fact]
    public async Task Retention_DeletesOnlyExpiredRows()
    {
        var now = T0;
        await _store.IngestPageAsync(AgentId, Page(
            Metrics(1, Point(MetricNames.CpuTotalPct, null, now.AddDays(-400), 1), Point(MetricNames.CpuTotalPct, null, now.AddDays(-1), 2)),
            Raw(2, "future.kind", "{}")), Now, _ct);

        var result = await _store.ApplyRetentionAsync(now.AddDays(100), metricsDays: 396, rawSamplesDays: 30, unknownDays: 90, queryStatsDays: 90, _ct);

        result.Metrics.Should().Be(1);
        (await _store.CountAsync("metrics", AgentId, _ct)).Should().Be(1);
        (await _store.CountAsync("raw_batches", AgentId, _ct)).Should().Be(0, "raw batches were created at TestData.Now, over 90 days before");
    }

    /// <summary>Metrics on three consecutive days; ingested on the last one (raw batches carry the ingest time).</summary>
    private async Task<DateTime> ThreeDaysAsync()
    {
        var day = T0.Date;
        await _store.IngestPageAsync(AgentId, Page(Metrics(1,
            Point(MetricNames.CpuTotalPct, null, day.AddHours(10), 1),
            Point(MetricNames.CpuTotalPct, null, day.AddDays(1).AddHours(10), 2),
            Point(MetricNames.CpuTotalPct, null, day.AddDays(2).AddHours(10), 3))), day.AddDays(2).AddHours(11), _ct);
        return day.AddDays(2).AddHours(12);
    }

    [Fact]
    public async Task SizeCap_UnderTheCap_DeletesNothing()
    {
        var now = await ThreeDaysAsync();

        var result = await _store.EnforceSizeCapAsync(now, maxBytes: long.MaxValue, keepDays: 1, _ct);

        result.Should().Be(new SizeCapResult(0, result.UsedBytes, StillOver: false));
        result.UsedBytes.Should().BePositive();
        (await _store.CountAsync("metrics", AgentId, _ct)).Should().Be(3);
    }

    [Fact]
    public async Task SizeCap_DeletesTheOldestDaysFirst_ButNeverTheMostRecentDay()
    {
        var now = await ThreeDaysAsync();

        // A cap no store can meet: the oldest days go one at a time, the last day is kept and the result says so.
        var result = await _store.EnforceSizeCapAsync(now, maxBytes: 0, keepDays: 1, _ct);

        result.DaysRemoved.Should().Be(2);
        result.StillOver.Should().BeTrue();
        (await _store.GetSeriesAsync(AgentId, MetricNames.CpuTotalPct, string.Empty, new TimeRange(T0.Date, now), TimeSpan.FromMinutes(1), _ct))
            .Should().ContainSingle().Which.Avg.Should().Be(3);
    }

    [Fact]
    public async Task MetricExtent_CoversStoredMinutes()
    {
        (await _store.GetMetricExtentAsync(AgentId, _ct)).Should().BeNull();
        await _store.IngestPageAsync(AgentId, Page(Metrics(1,
            Point(MetricNames.CpuTotalPct, null, T0, 1), Point(MetricNames.CpuTotalPct, null, T0.AddMinutes(30), 1))), Now, _ct);

        (await _store.GetMetricExtentAsync(AgentId, _ct)).Should().Be((T0, T0.AddMinutes(30)));
    }

    [Fact]
    public async Task Store_ReopensAnExistingDatabase()
    {
        await _store.IngestPageAsync(AgentId, Page(Metrics(3, Point(MetricNames.CpuTotalPct, null, T0, 1))), Now, _ct);
        _store.Dispose();

        using var reopened = Store(_dir);
        (await reopened.GetAgentStateAsync(AgentId, _ct))!.Cursor.Should().Be(3);
    }

    [Fact]
    public async Task DuckDb_RollsBackAppenderRows_WithTheTransaction()
    {
        // The ingest design relies on appenders joining the connection's transaction: a failed page must leave
        // neither rows nor a moved cursor behind.
        using var conn = new DuckDBConnection($"Data Source={_dir.File("rollback.duckdb")}");
        await conn.OpenAsync(_ct);
        await using (var create = conn.CreateCommand())
        {
            create.CommandText = "CREATE TABLE t (v INTEGER);";
            await create.ExecuteNonQueryAsync(_ct);
        }

        await using (var tx = await conn.BeginTransactionAsync(_ct))
        {
            using (var appender = conn.CreateAppender("t"))
            {
                appender.CreateRow().AppendValue((int?)1).EndRow();
                appender.CreateRow().AppendValue((int?)2).EndRow();
            }

            await tx.RollbackAsync(_ct);
        }

        await using var count = conn.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM t;";
        Convert.ToInt64(await count.ExecuteScalarAsync(_ct), System.Globalization.CultureInfo.InvariantCulture).Should().Be(0);
    }
}
