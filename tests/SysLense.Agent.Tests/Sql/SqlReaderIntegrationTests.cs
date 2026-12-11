using Microsoft.Data.SqlClient;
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

        // The plan cache is volatile: under memory pressure SQL Server evicts unused plans within a second (seen on LocalDB on a
        // machine low on free RAM, which made this test flaky). A plan whose batch is still executing is in use and is never
        // evicted, so the seeded statement runs in a batch that then waits until the reads are done. GROUP BY keeps the statement
        // out of simple parameterization, so its statistics belong to that batch plan.
        await using var holder = await db.OpenAsync(db.Database);
        using var release = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await using var hold = new SqlCommand(
            "SELECT CustomerId, COUNT(*) FROM dbo.Orders WHERE CustomerId = 1 AND Note = N'customer 1' GROUP BY CustomerId; WAITFOR DELAY '00:02:00';",
            holder) { CommandTimeout = 0 };
        var running = hold.ExecuteNonQueryAsync(release.Token);
        try
        {
            await WaitUntilWaitingAsync(holder.ServerProcessId);

            var snapshot = await _reader.ReadPlanCacheAsync(db.Target, 500, Ct);
            var texts = await _reader.ReadStatementTextsAsync(db.Target, snapshot.Rows, Ct);
            texts.Should().HaveCount(snapshot.Rows.Count);
            var deltas = snapshot.Rows.Select(r => new PlanCacheDelta(r.QueryHash, r.PlanHash, r, r.Executions, 1, 1, 1, 0, 0, 0)).ToList();
            var queries = SqlMapping.FromPlanCache(deltas, texts).Where(q => q.Text is not null).ToList();

            queries.Should().Contain(q => q.Text!.Contains("FROM dbo.Orders WHERE CustomerId", StringComparison.Ordinal), "the held plan cannot be evicted");
            queries.Should().OnlyContain(q => !q.Text!.Contains("customer 1", StringComparison.Ordinal));
        }
        finally
        {
            await release.CancelAsync();
            try
            {
                await running;
            }
            catch (Exception ex) when (ex is SqlException or OperationCanceledException)
            {
                // Expected: the waiting batch is cancelled.
            }
        }
    }

    /// <summary>Waits (up to 30 s) until the given session reached the WAITFOR, i.e. the statement before it has completed.</summary>
    private async Task WaitUntilWaitingAsync(int sessionId)
    {
        await using var c = await db.OpenAsync("master");
        await using var cmd = new SqlCommand("SELECT command FROM sys.dm_exec_requests WHERE session_id = @id;", c);
        cmd.Parameters.AddWithValue("@id", sessionId);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while ((await cmd.ExecuteScalarAsync(Ct)) as string is not "WAITFOR")
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the seeded statement should finish within seconds");
            await Task.Delay(50, Ct);
        }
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
    public async Task CommandLog_IsReadWhereItExists_FromTheCursor()
    {
        var p = await ProbeAsync();
        var clock = new ServerClock(true, p.TzOffsetMinutes);
        (await _reader.ReadCommandLogAsync(db.Target, clock, "tempdb", 0, DateTime.Now.AddDays(-1), 100, Ct)).Access.Should().Be(CommandLogAccess.Missing);

        // The table as Ola Hallengren's maintenance solution creates it (synthetic rows).
        await db.ExecAsync(db.Database, """
            IF OBJECT_ID(N'dbo.CommandLog', N'U') IS NULL
            BEGIN
                CREATE TABLE dbo.CommandLog (ID int IDENTITY PRIMARY KEY, DatabaseName sysname NULL, SchemaName sysname NULL, ObjectName sysname NULL,
                    ObjectType char(2) NULL, IndexName sysname NULL, IndexType tinyint NULL, StatisticsName sysname NULL, PartitionNumber int NULL,
                    ExtendedInfo xml NULL, Command nvarchar(max) NOT NULL, CommandType nvarchar(60) NOT NULL, StartTime datetime2(7) NOT NULL,
                    EndTime datetime2(7) NULL, ErrorNumber int NULL, ErrorMessage nvarchar(max) NULL);
                INSERT dbo.CommandLog (DatabaseName, SchemaName, ObjectName, IndexName, ExtendedInfo, Command, CommandType, StartTime, EndTime, ErrorNumber)
                VALUES (N'SalesDemo', N'dbo', N'Orders', N'IX_Orders_Customer',
                        N'<ExtendedInfo><PageCount>1200</PageCount><Fragmentation>42.5</Fragmentation></ExtendedInfo>',
                        N'ALTER INDEX [IX_Orders_Customer] ON [SalesDemo].[dbo].[Orders] REBUILD WITH (ONLINE = OFF)', N'ALTER_INDEX',
                        DATEADD(MINUTE, -30, SYSDATETIME()), DATEADD(MINUTE, -28, SYSDATETIME()), 0),
                       (N'SalesDemo', N'dbo', N'Orders', NULL, NULL, N'UPDATE STATISTICS [SalesDemo].[dbo].[Orders]', N'UPDATE_STATISTICS',
                        DATEADD(MINUTE, -27, SYSDATETIME()), NULL, NULL);
            END
            """);

        var all = await _reader.ReadCommandLogAsync(db.Target, clock, db.Database, 0, DateTime.Now.AddDays(-1), 100, Ct);
        all.Access.Should().Be(CommandLogAccess.Readable);
        all.Commands.Should().HaveCount(2);
        var rebuild = all.Commands[0];
        rebuild.Operation.Should().Be("REBUILD");
        rebuild.PageCount.Should().Be(1200);
        rebuild.FragmentationPct.Should().Be(42.5);
        rebuild.StartUtc.Should().BeCloseTo(DateTime.UtcNow.AddMinutes(-30), TimeSpan.FromMinutes(2));
        (rebuild.EndUtc - rebuild.StartUtc).Should().BeCloseTo(TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(1));
        all.Commands[1].Should().Match<SysLense.Contracts.Payloads.SqlMaintenanceCommand>(c => c.CommandType == "UPDATE_STATISTICS" && c.EndUtc == null && c.Operation == null);

        (await _reader.ReadCommandLogAsync(db.Target, clock, db.Database, all.Commands[0].Id, DateTime.Now.AddDays(-1), 100, Ct)).Commands
            .Should().ContainSingle().Which.Id.Should().Be(all.Commands[1].Id);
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
