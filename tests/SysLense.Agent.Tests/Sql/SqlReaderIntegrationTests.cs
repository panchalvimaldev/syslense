using SysLense.Agent.Collectors;
using SysLense.Agent.Configuration;
using SysLense.Agent.Sql;
using SysLense.Agent.Tests.Support;
using SysLense.Contracts;

namespace SysLense.Agent.Tests.Sql;

/// <summary>Every reader query against a real SQL Server 2016+ (LocalDB by default), through managed networking only.</summary>
[Trait("Category", "Integration")]
public class SqlReaderIntegrationTests(LocalDbFixture db) : IClassFixture<LocalDbFixture>
{
    private static readonly DateTime Now = DateTime.UtcNow;
    private readonly SqlReader _reader = new(TestOptions.Create());
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<SqlProbe> ProbeAsync()
    {
        db.SkipIfUnavailable();
        return await _reader.ProbeAsync(db.Target, Ct);
    }

    [Fact]
    public async Task Probe_ReportsVersionLoginPermissionsAndDatabases()
    {
        var p = await ProbeAsync();

        p.MajorVersion.Should().BeGreaterThanOrEqualTo(13);
        p.LoginName.Should().NotBeNullOrEmpty();
        p.StartTimeUtc.Should().BeBefore(DateTime.UtcNow.AddMinutes(1));
        p.Databases.Should().Contain(d => d.Name == db.Database && d.QueryStoreOn && !d.IsSystem);
        p.Databases.Should().NotContain(d => d.Name == "tempdb");
    }

    [Fact]
    public async Task ActivityQueries_ReturnData()
    {
        await ProbeAsync();

        var counters = await _reader.ReadCountersAsync(db.Target, Ct);
        if (counters.Count > 0) // LocalDB exposes no performance counters.
        {
            new SqlCounterSampler().Sample(counters, Now).Select(s => s.Metric).Should().Contain([MetricNames.SqlPageLifeExpectancyS,
                MetricNames.SqlTotalServerMemoryBytes, MetricNames.SqlUserConnections]);
        }

        (await _reader.ReadWaitsAsync(db.Target, Ct)).Should().NotBeEmpty();
        (await _reader.ReadRequestsAsync(db.Target, 0, Ct)).Should().NotContain(r => r.ProgramName == "SysLense Agent");

        var memory = await _reader.ReadMemoryAsync(db.Target, Now, Ct);
        memory.TotalServerMemoryKb.Should().BeGreaterThan(0);
        memory.MaxServerMemoryMb.Should().BeGreaterThan(0);
        memory.TopClerks.Should().NotBeEmpty();
    }

    [Fact]
    public async Task PlanCache_AndStatementTexts_AreRedacted()
    {
        await ProbeAsync();
        // Other fixtures create and drop databases in parallel, which can flush LocalDB's plan cache: re-seed it just before reading.
        for (var i = 1; i <= 3; i++)
        {
            await db.ExecAsync(db.Database, $"SELECT COUNT(*) FROM dbo.Orders WHERE CustomerId = {i} AND Note = N'customer {i}';");
        }

        var snapshot = await _reader.ReadPlanCacheAsync(db.Target, 500, Ct);
        snapshot.Rows.Should().NotBeEmpty();
        var ours = snapshot.Rows.Take(200).ToList(); // Entries can be evicted between the two reads (text then null).
        var texts = await _reader.ReadStatementTextsAsync(db.Target, ours, Ct);
        texts.Should().HaveCount(ours.Count);
        var deltas = ours.Select(r => new PlanCacheDelta(r.QueryHash, r.PlanHash, r, r.Executions, 1, 1, 1, 0, 0, 0)).ToList();
        SqlMapping.FromPlanCache(deltas, texts).Where(q => q.Text is not null).Should().NotBeEmpty()
            .And.OnlyContain(q => !q.Text!.Contains("customer 1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task QueryStore_ReturnsTheScratchDatabaseQueries_Redacted()
    {
        await ProbeAsync();

        var rows = await _reader.ReadQueryStoreAsync(db.Target, db.Database, DateTimeOffset.UtcNow.AddHours(-2), DateTimeOffset.UtcNow.AddHours(1), 400, Ct);

        var stats = SqlMapping.FromQueryStore(db.Database, rows, 50);
        stats.Should().Contain(q => q.Text != null && q.Text.Contains("FROM dbo.Orders", StringComparison.Ordinal) && q.Executions >= 1);
        stats.Should().OnlyContain(q => q.Text == null || !q.Text.Contains("customer", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Config_JobsAndBackups_Read()
    {
        var p = await ProbeAsync();
        var clock = new ServerClock(true, p.TzOffsetMinutes);

        var config = await _reader.ReadConfigAsync(db.Target, p, clock, Now, Ct);
        config.MajorVersion.Should().Be(p.MajorVersion);
        config.Configurations.Should().Contain(c => c.Name == "max degree of parallelism");
        var scratch = config.Databases.Single(d => d.Name == db.Database);
        scratch.QueryStoreState.Should().Be("READ_WRITE");
        scratch.Files.Should().Contain(f => f.Type == "ROWS").And.Contain(f => f.Type == "LOG");
        config.TempdbDataFiles.Should().BeGreaterThan(0);

        if (p.MsdbJobs)
        {
            var jobs = await _reader.ReadJobsAsync(db.Target, clock, Now, Ct);
            jobs.Instance.Should().Be("TEST");
            await _reader.ReadJobHistoryAsync(db.Target, clock, 0, DateTime.Now.AddDays(-7), 100, Ct);
        }

        if (p.MsdbBackups)
        {
            (await _reader.ReadBackupsAsync(db.Target, clock, p.TzOffsetMinutes, 0, DateTime.Now.AddDays(-30), 100, Ct))
                .Where(b => b.FinishUtc < b.StartUtc).Should().BeEmpty();
        }
    }

    [Fact]
    public async Task Indexes_AndFragmentation_DescribeTheScratchTables()
    {
        var p = await ProbeAsync();
        var clock = new ServerClock(true, p.TzOffsetMinutes);

        var indexes = await _reader.ReadIndexesAsync(db.Target, clock, db.Database, p.StartTimeUtc, Now, Ct);
        indexes.Indexes.Should().Contain(i => i.Table == "Orders" && i.Name == "IX_Orders_Customer" && i.KeyColumns == "CustomerId DESC"
            && i.IncludedColumns == "Total" && i.Rows == 5000);
        indexes.Indexes.Should().Contain(i => i.Table == "Orders" && i.IsPrimaryKey && i.Type == "CLUSTERED");
        indexes.Indexes.Should().Contain(i => i.Table == "AuditHeap" && i.IndexId == 0 && i.Type == "HEAP");

        var fragmentation = await _reader.ReadFragmentationAsync(db.Target, db.Database, 1, 131072, Ct);
        fragmentation.Should().Contain(f => f.Table == "Orders" && f.Mode == "LIMITED");
        fragmentation.Should().Contain(f => f.Table == "AuditHeap" && f.IndexId == 0 && f.Mode == "DETAILED" && f.ForwardedRecords > 0);
    }

    [Fact]
    public async Task ErrorLog_IsReadableLocally()
    {
        var p = await ProbeAsync();
        if (p.ErrorLogPath is null || !File.Exists(p.ErrorLogPath))
        {
            Assert.Skip("The instance's error log is not readable by this user.");
        }

        var (lines, state) = SqlErrorLogTail.Read(p.ErrorLogPath, null);

        lines.Should().NotBeEmpty();
        state.Position.Should().BeGreaterThan(0);
        SqlErrorLogParser.Classify(lines, new ServerClock(true, p.TzOffsetMinutes).ToUtc).Should().Contain(e => e.Category == "restart");
    }

    [Fact]
    public async Task Collectors_EndToEnd_AgainstTheRealInstance()
    {
        await ProbeAsync();
        var options = TestOptions.Create(o =>
        {
            o.Collectors.Sql.AutoDiscover = false;
            var instance = new SqlInstanceOptions { Name = "TEST", Server = db.Server! };
            instance.IncludeDatabases.Add(db.Database);
            o.Collectors.Sql.Instances.Add(instance);
            o.Collectors.Sql.OffPeakStartHour = 0;
            o.Collectors.Sql.OffPeakEndHour = 0;
            o.Collectors.Sql.FragmentationDay = DateTime.Now.DayOfWeek;
        });
        var reader = new SqlReader(options);
        var registry = new SqlInstanceRegistry(reader, new SqlTargetTests.FakeDiscovery(), options);
        var store = new FakeBatchStore();

        var context = new CollectorContext(DateTime.UtcNow);
        await new SqlActivityCollector(registry, reader, store, options).CollectAsync(context, Ct);
        await new SqlInventoryCollector(registry, reader, store, options).CollectAsync(context, Ct);
        await new SqlIndexCollector(registry, reader, store, options, TimeProvider.System).CollectAsync(context, Ct);

        store.Batches.Select(b => b.Kind).Should().Contain([BatchKinds.SqlStatus, BatchKinds.SqlMemory, BatchKinds.SqlConfig, BatchKinds.SqlIndexes,
            BatchKinds.SqlFragmentation]);
        store.Batches.Single(b => b.Kind == BatchKinds.SqlStatus).PayloadJson.Should().Contain("\"connected\":true");
        store.Batches.Where(b => b.Kind == BatchKinds.SqlIndexes).Should().ContainSingle().Which.PayloadJson.Should().Contain(db.Database);
    }
}
