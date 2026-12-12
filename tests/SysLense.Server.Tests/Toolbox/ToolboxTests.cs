using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SysLense.Contracts;
using SysLense.Contracts.Api;
using SysLense.Contracts.Payloads;
using SysLense.Core.Toolbox;
using SysLense.Server.Agents;
using SysLense.Server.Storage;
using SysLense.Server.Tests.Storage;
using SysLense.Server.Tests.Support;
using SysLense.Server.Toolbox;
using static SysLense.Server.Tests.Support.TestData;

namespace SysLense.Server.Tests.Toolbox;

/// <summary>The toolbox checks (SPEC §5) on synthetic data in a real DuckDB store.</summary>
public sealed class ToolboxTests : IDisposable
{
    private static readonly DateTime T = SqlStoreTests.T0;
    private static readonly string[] s_specChecks =
    [
        "server_overview", "resource_summary", "find_spikes", "iis_traffic", "iis_requests_window", "iis_scanners", "iis_config", "sql_memory",
        "sql_top_queries", "sql_running_samples", "sql_jobs", "sql_backups", "sql_index_usage", "sql_index_maintenance", "sql_heaps", "sql_config",
        "windows_events", "scheduled_tasks", "custom_log", "end_of_support",
    ];

    private readonly List<IDisposable> _cleanup = [];
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    public void Dispose()
    {
        foreach (var d in Enumerable.Reverse(_cleanup))
        {
            d.Dispose();
        }
    }

    private async Task<ToolboxRunner> RunnerAsync(IReadOnlyList<BatchItem> items, Action<SysLense.Server.Configuration.ServerOptions>? configure = null)
    {
        var dir = new TempDirectory();
        var store = Store(dir);
        _cleanup.Add(dir);
        _cleanup.Add(store);
        if (items.Count > 0)
        {
            await store.IngestPageAsync(LocalAgent.Id, Page([.. items.Select((item, i) => item with { Cursor = i + 1 })]), T, _ct);
        }

        var services = new ServiceCollection().AddSingleton(store).AddSingleton<TimeProvider>(Clock(T))
            .AddSingleton<Microsoft.Extensions.Options.IOptionsMonitor<SysLense.Server.Configuration.ServerOptions>>(Options(configure)).AddToolbox().BuildServiceProvider();
        _cleanup.Add(services);
        return services.GetRequiredService<ToolboxRunner>();
    }

    private Task<CheckResult> RunAsync(ToolboxRunner runner, string check, CheckRequest? request = null) =>
        runner.RunAsync(check, request ?? new CheckRequest(), _ct);

    private static JsonElement Json(CheckResult result) => JsonDocument.Parse(ToolboxJson.Serialize(result)).RootElement.GetProperty("data");

    // ------------------------------------------------------------------ synthetic data

    private const long Ram = 16L << 30;

    /// <summary>Two hours of minutes before T, with a CPU spike, a memory squeeze, a disk-latency spike and a page-life drop.</summary>
    internal static IReadOnlyList<BatchItem> FullData()
    {
        var perf = new List<MetricPoint>();
        var sql = new List<MetricPoint>();
        for (var i = 0; i < 120; i++)
        {
            var m = T.AddMinutes(-120 + i);
            perf.Add(Point(MetricNames.CpuTotalPct, null, m, i is >= 60 and < 65 ? 95 : 20));
            perf.Add(Point(MetricNames.MemAvailableBytes, null, m, i is >= 70 and < 73 ? 1.0 * (1L << 30) : 8.0 * (1L << 30)));
            perf.Add(Point(MetricNames.MemCommittedBytes, null, m, 6.0 * (1L << 30)));
            perf.Add(Point(MetricNames.DiskReadsPerSec, "_Total", m, 100));
            perf.Add(Point(MetricNames.DiskWritesPerSec, "_Total", m, 50));
            perf.Add(Point(MetricNames.DiskReadBytesPerSec, "_Total", m, 1e6));
            perf.Add(Point(MetricNames.DiskWriteBytesPerSec, "_Total", m, 5e5));
            perf.Add(Point(MetricNames.DiskReadLatencyMs, "_Total", m, i == 80 ? 50 : 2));
            perf.Add(Point(MetricNames.DiskWriteLatencyMs, "_Total", m, 3));
            perf.Add(Point(MetricNames.NetBytesInPerSec, "eth0", m, 1e6));
            perf.Add(Point(MetricNames.NetBytesOutPerSec, "eth0", m, 2e6));
            sql.Add(Point(MetricNames.SqlPageLifeExpectancyS, "SQL1", m, i is >= 90 and < 95 ? 300 : 3000));
            sql.Add(Point(MetricNames.SqlTotalServerMemoryBytes, "SQL1", m, 4.0 * (1L << 30)));
            sql.Add(Point(MetricNames.SqlTargetServerMemoryBytes, "SQL1", m, 6.0 * (1L << 30)));
        }

        var items = new List<BatchItem>
        {
            Item(0, BatchKinds.HostSnapshot, Host(T, Ram), ContractsJsonContext.Default.HostSnapshotPayload),
            Metrics(0, [.. perf]),
            Metrics(0, [.. sql]) with { Kind = BatchKinds.SqlCounters },
            Item(0, BatchKinds.PerfDiskSpace, new DiskSpacePayload(T.AddHours(-2), [new("C:", "System", "NTFS", 100L << 30, 60L << 30)]),
                ContractsJsonContext.Default.DiskSpacePayload),
            Item(0, BatchKinds.PerfDiskSpace, new DiskSpacePayload(T.AddMinutes(-1), [new("C:", "System", "NTFS", 100L << 30, 58L << 30)]),
                ContractsJsonContext.Default.DiskSpacePayload),
            Item(0, BatchKinds.PerfProcesses, new ProcessesPayload(T.AddMinutes(-1), 60, [],
                [new(10, "sqlservr", null, 5, 4L << 30, 4L << 30), new(20, "w3wp", "AppPool1", 3, 2L << 30, 2L << 30)], new AgentFootprint(0.1, 50 << 20, 90 << 20)),
                ContractsJsonContext.Default.ProcessesPayload),
        };
        items.AddRange(IisData());
        items.AddRange(SqlStoreTests.AllKinds(T));
        items.AddRange(SqlExtras());
        items.AddRange(LogsStoreTests.AllKinds(T));
        return items;
    }

    private static IEnumerable<BatchItem> IisData()
    {
        string[] logged = ["date", "time", "cs-method", "cs-uri-stem", "sc-status", "time-taken", "sc-bytes", "c-ip"];
        yield return Item(0, BatchKinds.IisSites, new IisSitesPayload(T, true,
        [
            new(1, "app.example.org", @"C:\logs\W3SVC1", "W3C", true, logged, logged, [], null, T, 0, 1000, 0, null,
                [new("http", "*:80:"), new("https", "203.0.113.10:443:app.example.org")], new IisRequestFiltering(true, [".config", ".mdf"], [])),
            new(2, "intranet", @"C:\logs\W3SVC2", "W3C", true, ["date", "time", "cs-uri-stem", "sc-status"], [], ["time-taken", "sc-bytes"], null, T, 0, 10, 0, null,
                [new("http", "192.0.2.10:8080:")], new IisRequestFiltering(false, [], [".aspx"])),
        ], null), ContractsJsonContext.Default.IisSitesPayload);

        var rows = new List<IisRequestAggregate>();
        var clients = new List<IisClientAggregate>();
        for (var i = 0; i < 120; i++)
        {
            var m = T.AddMinutes(-120 + i);
            var busy = i is >= 30 and < 60 ? 3 : 1;
            rows.Add(new(1, "*", null, m, 100 * busy, 90 * busy, 0, 10 * busy, 0, 50, 120, 300, 5000 * busy, 1_000_000 * busy, 50_000));
            rows.Add(new(2, "*", null, m, 10, 10, 0, 0, 0, null, null, null, null, null, null));
            rows.Add(new(1, "GET", "/api/orders/{id}", m, 60, 60, 0, 0, 0, 80, 150, 300, 4800, 600_000, 10_000));
            rows.Add(new(1, "GET", "/backup.zip", m, 1, 0, 0, 1, 0, 2, 2, 2, 2, 100, 100));
            rows.Add(new(1, "GET", "/.env", m, 1, 0, 0, 1, 0, 2, 2, 2, 2, 100, 100));
            clients.Add(new(1, "203.0.113.9", m, 30, 30, 30, 0, 60, 2, 3000, 25,
                [new("/backup.zip", 10), new("/.env", 10), new("/wp-admin/", 10)], "scanner/1.0"));
            clients.Add(new(1, "198.51.100.20", m, 70, 0, 0, 0, 5600, 300, 700_000, 3, [new("/api/orders/{id}", 60)], "Mozilla/5.0"));
            // Many 404s, but mostly answered: not a scanner. And only 404s, but too few: not a scanner.
            clients.Add(new(1, "198.51.100.30", m, 60, 12, 12, 0, 1000, 50, 100_000, 10, [new("/old-page", 12)], "Mozilla/5.0"));
            clients.Add(new(1, "192.0.2.50", m, 4, 4, 4, 0, 10, 3, 400, 4, [new("/.git/config", 4)], "probe/2"));
        }

        yield return Item(0, BatchKinds.IisRequests, new IisRequestsPayload(rows), ContractsJsonContext.Default.IisRequestsPayload);
        yield return Item(0, BatchKinds.IisClients, new IisClientsPayload(clients), ContractsJsonContext.Default.IisClientsPayload);
        yield return Item(0, BatchKinds.IisSamples, new IisSamplesPayload(
        [
            new(T.AddMinutes(-45), 1, "GET", "/api/orders/7", null, "app.example.org", 200, 0, 0, 9000, 5000, 300, "198.51.100.20", null, "Mozilla/5.0", ["slow"]),
            new(T.AddMinutes(-40), 1, "POST", "/api/report", null, "app.example.org", 500, 0, 0, 4000, 200, 300, "198.51.100.20", null, "Mozilla/5.0", ["error"]),
        ]), ContractsJsonContext.Default.IisSamplesPayload);
    }

    private static IEnumerable<BatchItem> SqlExtras()
    {
        yield return Item(0, BatchKinds.SqlJobHistory, new SqlJobHistoryPayload("SQL1",
        [
            new(20, "j2", "Backup", 0, "(Job outcome)", T.AddMinutes(-20), 600, "Succeeded", null, null, "The job succeeded."),
            new(21, "j3", "Index Maintenance", 1, "Optimize", T.AddMinutes(-15), 900, "Succeeded", 0, 0, "Msg 1205: deadlock victim. Error ignored."),
            new(22, "j3", "Index Maintenance", 0, "(Job outcome)", T.AddMinutes(-15), 900, "Succeeded", null, null, "The job succeeded."),
        ]), ContractsJsonContext.Default.SqlJobHistoryPayload);
        yield return Item(0, BatchKinds.SqlBackups, new SqlBackupsPayload("SQL1",
        [
            new(10, "Shop", "Differential", T.AddHours(-3), T.AddHours(-3).AddMinutes(2), 100_000_000, null, false, false, "Disk", "FULL"),
            new(11, "Shop", "Differential", T.AddHours(-2), T.AddHours(-2).AddMinutes(3), 150_000_000, null, false, false, "Disk", "FULL"),
        ]), ContractsJsonContext.Default.SqlBackupsPayload);
        yield return Item(0, BatchKinds.SqlCommandLog, new SqlCommandLogPayload("SQL1", "master",
        [
            new(1, "Shop", "dbo", "Orders", "IX_Orders_Customer", "ALTER_INDEX", "REBUILD", T.AddMinutes(-15), T.AddMinutes(-5), 0, null, 128_000, 42.5),
            new(2, "Shop", "dbo", "Orders", null, "UPDATE_STATISTICS", null, T.AddMinutes(-5), T.AddMinutes(-4), null, null, null, null),
            new(3, "Shop2", "dbo", "Orders", "IX_Orders_Customer", "ALTER_INDEX", "REORGANIZE", T.AddMinutes(-4), T.AddMinutes(-3), 1205, "deadlock", 9000, 12),
        ]), ContractsJsonContext.Default.SqlCommandLogPayload);
    }

    // ------------------------------------------------------------------ every check

    [Fact]
    public async Task TheToolbox_HasExactlyTheChecksOfSpec5_EachDescribed()
    {
        var runner = await RunnerAsync([]);

        runner.Checks.Select(c => c.Name).Should().BeEquivalentTo(s_specChecks);
        runner.Checks.Should().OnlyContain(c => c.Description.Length > 20);
        runner.Find("FIND_SPIKES")!.Parameters.Single(p => p.Kind == CheckParameterKind.Metric).Choices.Should()
            .Equal("cpu", "memory", "ple", "disk_latency", "network");
    }

    [Fact]
    public async Task OnAnEmptyStore_EveryCheck_IsUnavailable_WithAReason()
    {
        var runner = await RunnerAsync([]);

        foreach (var check in s_specChecks)
        {
            var result = await RunAsync(runner, check, new CheckRequest(Metric: "cpu"));
            result.Available.Should().BeFalse(check);
            result.Reason.Should().NotBeNullOrWhiteSpace(check);
            result.Check.Should().Be(check);
        }
    }

    [Fact]
    public async Task WithData_EveryCheck_Answers_Fast_AndItsOutputIsCapped()
    {
        var runner = await RunnerAsync(FullData());

        foreach (var check in s_specChecks)
        {
            var watch = Stopwatch.StartNew();
            var result = await RunAsync(runner, check, new CheckRequest(T.AddHours(-24), T.AddHours(1), Metric: "cpu", Top: 1000));
            watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), check);

            result.Available.Should().BeTrue($"{check}: {result.Reason}");
            result.Summary.Should().NotBeNullOrWhiteSpace(check);
            ToolboxJson.Serialize(result).Length.Should().BeLessThan(200_000, check);
        }
    }

    [Fact]
    public async Task Windows_DefaultTo24Hours_AreCappedAt45Days_AndMustRunForwards()
    {
        var runner = await RunnerAsync(FullData());

        var ok = await RunAsync(runner, "resource_summary");
        Json(ok).GetProperty("window").GetProperty("fromUtc").GetDateTime().Should().Be(T.AddHours(-24));

        var wide = await RunAsync(runner, "resource_summary", new CheckRequest(T.AddDays(-400), T));
        wide.Notes.Should().ContainMatch("*shortened*45 days*");
        Json(wide).GetProperty("window").GetProperty("fromUtc").GetDateTime().Should().Be(T.AddDays(-45));

        var backwards = await RunAsync(runner, "resource_summary", new CheckRequest(T, T.AddHours(-1)));
        backwards.Available.Should().BeFalse();
        backwards.Reason.Should().Contain("start must be before");

        (await RunAsync(runner, "no_such_check")).Reason.Should().Contain("no check named");
    }

    [Fact]
    public async Task TheStoreReadHelper_RunsOnlySelects()
    {
        using var dir = new TempDirectory();
        using var store = Store(dir);

        (await store.ReadAsync("WITH x AS (SELECT 1 AS v) SELECT v FROM x;", r => r.GetInt32(0), _ct)).Should().Equal(1);
        var write = () => store.ReadAsync("DELETE FROM metrics;", r => 0, _ct);
        await write.Should().ThrowAsync<ArgumentException>();
    }

    // ------------------------------------------------------------------ host

    [Fact]
    public async Task ServerOverview_DescribesTheMachine_SqlServer_Iis_AndTheCollectedPeriod()
    {
        var runner = await RunnerAsync(FullData());

        var r = await RunAsync(runner, "server_overview");

        r.Summary.Should().Contain("WEB01").And.Contain("Windows Server 2022").And.Contain("1 SQL Server instance").And.Contain("2 IIS site");
        var data = Json(r);
        data.GetProperty("sqlServer")[0].GetProperty("edition").GetString().Should().Be("Standard");
        data.GetProperty("collected").GetProperty("fromUtc").GetDateTime().Should().Be(T.AddMinutes(-120));
        data.GetProperty("collected").GetProperty("gaps").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task ResourceSummary_GivesAvgP95Peak_DataMoved_SqlMemory_AndDiskGrowth()
    {
        var runner = await RunnerAsync(FullData());

        var r = await RunAsync(runner, "resource_summary");

        var metrics = Json(r).GetProperty("metrics").EnumerateArray().ToDictionary(m => m.GetProperty("metric").GetString() + "|" + m.GetProperty("unit").GetString());
        metrics["CPU|%"].GetProperty("peak").GetDouble().Should().Be(95);
        metrics["CPU|%"].GetProperty("avg").GetDouble().Should().BeApproximately((115 * 20 + 5 * 95) / 120.0, 0.01);
        metrics["CPU|%"].GetProperty("minutes").GetInt32().Should().Be(120);
        metrics["RAM used|% of RAM"].GetProperty("peak").GetDouble().Should().BeApproximately(93.75, 0.01);
        metrics["Disk IOPS (all disks)|IO/s"].GetProperty("avg").GetDouble().Should().Be(150);
        metrics["Network out|Mbps"].GetProperty("avg").GetDouble().Should().Be(16);

        var moved = Json(r).GetProperty("transferred");
        moved.GetProperty("networkInBytes").GetInt64().Should().Be(120L * 60 * 1_000_000);
        moved.GetProperty("networkPerMonthBytes").GetInt64().Should().Be(3_000_000L * 60 * 60 * 24 * 30);
        moved.GetProperty("webSentBytes").GetInt64().Should().Be((90 + 30 * 3) * 1_000_000L);

        var sql = Json(r).GetProperty("sqlServer")[0];
        sql.GetProperty("pageLifeLowest").GetDouble().Should().Be(300);
        sql.GetProperty("memoryTarget").GetProperty("avg").GetDouble().Should().Be(6);

        var disk = Json(r).GetProperty("disks")[0];
        disk.GetProperty("growthBytes").GetInt64().Should().Be(2L << 30);
        disk.GetProperty("usedPct").GetDouble().Should().Be(42);
    }

    [Theory]
    [InlineData("cpu", 95, 60)]
    [InlineData("memory", 93.75, 70)]
    [InlineData("disk_latency", 50, 80)]
    public async Task FindSpikes_FindsTheWorstMinutesAndPeriods(string metric, double worst, int atMinute)
    {
        var runner = await RunnerAsync(FullData());

        var r = await RunAsync(runner, "find_spikes", new CheckRequest(Metric: metric, Top: 3));

        var data = Json(r);
        data.GetProperty("worstMinutes")[0].GetProperty("value").GetDouble().Should().BeApproximately(worst, 0.01);
        data.GetProperty("worstMinutes").GetArrayLength().Should().Be(3);
        data.GetProperty("periods")[0].GetProperty("fromUtc").GetDateTime().Should().Be(T.AddMinutes(-120 + atMinute));
    }

    [Fact]
    public async Task FindSpikes_PageLife_ReportsDrops_AndNeedsAKnownMetric()
    {
        var runner = await RunnerAsync(FullData());

        var r = await RunAsync(runner, "find_spikes", new CheckRequest(Metric: "PLE"));
        var instance = Json(r).GetProperty("instances")[0];
        instance.GetProperty("instance").GetString().Should().Be("SQL1");
        instance.GetProperty("lowest").GetProperty("seconds").GetDouble().Should().Be(300);
        instance.GetProperty("drops")[0].GetProperty("minuteUtc").GetDateTime().Should().Be(T.AddMinutes(-30));

        (await RunAsync(runner, "find_spikes", new CheckRequest(Metric: "disk"))).Reason.Should().Contain("cpu, memory, ple, disk_latency, network");
        (await RunAsync(runner, "find_spikes")).Available.Should().BeFalse();
        (await RunAsync(runner, "find_spikes", new CheckRequest(Metric: "network"))).Available.Should().BeTrue();
    }

    [Fact]
    public async Task EndOfSupport_UsesTheShippedDateTable()
    {
        var runner = await RunnerAsync(FullData());

        var r = await RunAsync(runner, "end_of_support");

        var products = Json(r).GetProperty("products");
        products[0].GetProperty("dates").GetProperty("product").GetString().Should().Be("Windows Server 2022");
        products[0].GetProperty("state").GetString().Should().Be("Mainstream");
        products[1].GetProperty("dates").GetProperty("product").GetString().Should().Be("SQL Server 2019");
        products[1].GetProperty("state").GetString().Should().Be("Extended");
    }

    // ------------------------------------------------------------------ IIS

    [Fact]
    public async Task IisTraffic_PerDay_BusiestHours_PerSite_AndWarnsWhenBytesAreNotLogged()
    {
        var runner = await RunnerAsync(FullData());

        var r = await RunAsync(runner, "iis_traffic", new CheckRequest(Top: 2));

        var data = Json(r);
        data.GetProperty("days").EnumerateArray().Sum(d => d.GetProperty("requests").GetInt64()).Should().Be(120 * 110 + 30 * 200, "the data spans midnight");
        data.GetProperty("days").GetArrayLength().Should().Be(2);
        data.GetProperty("busiestHours").GetArrayLength().Should().Be(2);
        data.GetProperty("busiestHours")[0].GetProperty("hourUtc").GetDateTime().Should().Be(T.AddHours(-2));
        data.GetProperty("sites")[0].GetProperty("site").GetString().Should().Be("app.example.org");
        r.Notes.Should().ContainSingle(n => n.Contains("sc-bytes") && n.Contains("intranet") && !n.Contains("app.example.org"));
    }

    [Fact]
    public async Task IisRequestsWindow_RanksUrlsByTime_ClientsAndSlowest_AndFiltersBySite()
    {
        var runner = await RunnerAsync(FullData());

        var r = await RunAsync(runner, "iis_requests_window", new CheckRequest(Site: "APP.EXAMPLE.ORG"));
        var data = Json(r);
        data.GetProperty("topUrls")[0].GetProperty("url").GetString().Should().Be("/api/orders/{id}");
        data.GetProperty("topUrls")[0].GetProperty("totalSeconds").GetDouble().Should().Be(576);
        data.GetProperty("topClients")[0].GetProperty("client").GetString().Should().Be("198.51.100.20");
        data.GetProperty("slowest")[0].GetProperty("timeTakenMs").GetInt32().Should().Be(9000);

        (await RunAsync(runner, "iis_requests_window", new CheckRequest(Site: "intranet"))).Available.Should().BeFalse("site 2 only has totals");
        (await RunAsync(runner, "iis_requests_window", new CheckRequest(Site: "nope"))).Reason.Should().Contain("no IIS site named");
    }

    [Fact]
    public async Task IisScanners_FlagsClientsWithMany404s_AndWhatTheyProbedFor()
    {
        var runner = await RunnerAsync(FullData());

        var r = await RunAsync(runner, "iis_scanners");

        var client = Json(r).GetProperty("clients").EnumerateArray().Single();
        client.GetProperty("client").GetString().Should().Be("203.0.113.9");
        client.GetProperty("notFound").GetInt64().Should().Be(3600);
        client.GetProperty("probing").EnumerateArray().Select(e => e.GetString()).Should().BeEquivalentTo(ScannerPaths.Backup, ScannerPaths.Hidden, ScannerPaths.Admin);
        var worst = client.GetProperty("worstPeriod");
        worst.GetProperty("notFound").GetInt64().Should().Be(300, "30 a minute over the 10-minute period");
        (worst.GetProperty("toUtc").GetDateTime() - worst.GetProperty("fromUtc").GetDateTime()).Should().Be(TimeSpan.FromMinutes(10));
        Json(r).GetProperty("probing").EnumerateArray().Select(e => e.GetProperty("kind").GetString()).Should().Contain([ScannerPaths.Backup, ScannerPaths.Hidden]);
        r.Summary.Should().Contain("50+ 404s within 10 minutes, 80%+");
    }

    [Theory]
    [InlineData(30, 80, 10, new[] { "203.0.113.9", "192.0.2.50" })] // 40 404s in 10 minutes now counts.
    [InlineData(50, 15, 10, new[] { "203.0.113.9", "198.51.100.30" })] // 20% 404s now counts.
    [InlineData(50, 80, 1, new string[0])] // 30 in one minute is not 50.
    [InlineData(400, 80, 15, new[] { "203.0.113.9" })] // 450 in 15 minutes.
    public async Task IisScanners_TheRuleIsConfigurable(int minNotFound, int minPct, int minutes, string[] expected)
    {
        var runner = await RunnerAsync(FullData(), o =>
        {
            o.Toolbox.ScannerMinNotFound = minNotFound;
            o.Toolbox.ScannerMinNotFoundPct = minPct;
            o.Toolbox.ScannerWindowMinutes = minutes;
        });

        var r = await RunAsync(runner, "iis_scanners");

        Json(r).GetProperty("clients").EnumerateArray().Select(c => c.GetProperty("client").GetString()).Should().BeEquivalentTo(expected);
    }

    [Fact]
    public async Task IisConfig_ShowsCatchAllBindings_MissingFields_AndRiskyExtensionsNotFiltered()
    {
        var runner = await RunnerAsync(FullData());

        var r = await RunAsync(runner, "iis_config");

        var sites = Json(r).GetProperty("sites");
        var app = sites[0];
        app.GetProperty("bindings")[0].GetProperty("note").GetString().Should().StartWith("All unassigned");
        app.GetProperty("bindings")[1].GetProperty("note").ValueKind.Should().Be(JsonValueKind.Null);
        var notFiltered = app.GetProperty("requestFiltering").GetProperty("riskyNotFiltered").EnumerateArray().Select(e => e.GetString()).ToList();
        notFiltered.Should().Contain([".bak", ".zip", ".env"]).And.NotContain(".config");
        sites[1].GetProperty("bindings")[0].GetProperty("note").GetString().Should().Be("Bare IP 192.0.2.10, any host name");
        sites[1].GetProperty("requestFiltering").GetProperty("riskyNotFiltered").GetArrayLength().Should().Be(0, "only listed extensions are allowed");
        r.Summary.Should().Contain("missing useful log fields: intranet");
        r.Notes.Should().Contain(n => n.Contains("web.config"));
    }

    [Theory]
    [InlineData("http", "*:80:", "All unassigned addresses, any host name")]
    [InlineData("https", ":443:", "All unassigned addresses, any host name")]
    [InlineData("http", "198.51.100.7:80:", "Bare IP 198.51.100.7, any host name")]
    [InlineData("http", "[2001:db8::1]:80:", "Bare IP [2001:db8::1], any host name")]
    [InlineData("http", "*:80:www.example.org", null)]
    [InlineData("net.tcp", "808:*", null)]
    public void IisBindingNotes(string protocol, string info, string? expected) =>
        IisConfigCheck.BindingNote(new IisBinding(protocol, info)).Should().Be(expected);

    // ------------------------------------------------------------------ SQL Server

    [Fact]
    public async Task SqlMemory_ShowsSettings_UseAndOtherProcesses()
    {
        var runner = await RunnerAsync(FullData());

        var r = await RunAsync(runner, "sql_memory");

        var i = Json(r).GetProperty("instances")[0];
        i.GetProperty("heldMb").GetInt64().Should().Be(4_000_000 / 1024);
        i.GetProperty("pageLifeNowS").GetDouble().Should().Be(3000);
        Json(r).GetProperty("otherProcesses").EnumerateArray().Select(p => p.GetProperty("name").GetString()).Should().Equal("w3wp");
    }

    [Fact]
    public async Task SqlTopQueries_AndRunningSamples_ReadTheCollectedActivity()
    {
        var runner = await RunnerAsync(FullData());

        var byExec = await RunAsync(runner, "sql_top_queries", new CheckRequest(T.AddHours(-2), T.AddHours(2), By: "executions", Top: 1));
        Json(byExec).GetProperty("instances")[0].GetProperty("queries")[0].GetProperty("queryHash").GetString().Should().Be("0xQ2");
        (await RunAsync(runner, "sql_top_queries", new CheckRequest(By: "random"))).Reason.Should().Contain("cpu, duration, reads, executions");

        var running = await RunAsync(runner, "sql_running_samples", new CheckRequest(T.AddHours(-1), T.AddHours(1)));
        var i = Json(running).GetProperty("instances")[0];
        i.GetProperty("samples").GetInt64().Should().Be(3);
        i.GetProperty("blocked").GetInt64().Should().Be(1);
        i.GetProperty("longest")[0].GetProperty("sessionId").GetInt32().Should().Be(52);
    }

    [Fact]
    public async Task SqlJobs_FindsFailures_QuietErrors_AndOverlappingRuns()
    {
        var runner = await RunnerAsync(FullData());

        var r = await RunAsync(runner, "sql_jobs");

        var i = Json(r).GetProperty("instances")[0];
        i.GetProperty("failures").EnumerateArray().Should().Contain(f => f.GetProperty("job").GetString() == "Nightly Recalc");
        i.GetProperty("succeededWithErrorText")[0].GetProperty("job").GetString().Should().Be("Index Maintenance");
        var overlap = i.GetProperty("overlaps")[0];
        new[] { overlap.GetProperty("first").GetString(), overlap.GetProperty("second").GetString() }.Should().BeEquivalentTo("Backup", "Index Maintenance");
        overlap.GetProperty("overlapMinutes").GetDouble().Should().Be(5);
        i.GetProperty("history").GetProperty("historyRows").GetInt64().Should().Be(1000);
    }

    [Fact]
    public async Task SqlBackups_ListsPerDatabase_AndTheDifferentialTrend()
    {
        var runner = await RunnerAsync(FullData());

        var r = await RunAsync(runner, "sql_backups", new CheckRequest(T.AddDays(-2), T));

        var shop = Json(r).GetProperty("instances")[0].GetProperty("databases")[0];
        shop.GetProperty("database").GetString().Should().Be("Shop");
        shop.GetProperty("counts").GetProperty("Differential").GetInt32().Should().Be(2);
        shop.GetProperty("differentialTrend").GetProperty("growthPct").GetDouble().Should().Be(50);
        shop.GetProperty("lastFullUtc").GetDateTime().Should().Be(T.AddDays(-1).AddMinutes(10), "copy-only fulls do not count");
    }

    [Fact]
    public async Task SqlIndexUsage_FindsUnused_TemporaryLooking_AndFiltersByDatabaseAndTable()
    {
        var runner = await RunnerAsync(FullData());

        var r = await RunAsync(runner, "sql_index_usage", new CheckRequest(Database: "shop", Table: "dbo.Orders"));

        var db = Json(r).GetProperty("instances")[0].GetProperty("databases").EnumerateArray().Single();
        db.GetProperty("unused")[0].GetProperty("name").GetString().Should().Be("IX_Unused");
        db.GetProperty("temporaryLooking")[0].GetProperty("name").GetString().Should().Be("Temp_Test1");
        db.GetProperty("heaps").GetArrayLength().Should().Be(1);
        r.Notes.Should().Contain(n => n.Contains("Usage counts start"));
        (await RunAsync(runner, "sql_index_usage", new CheckRequest(Database: "Nope"))).Available.Should().BeFalse();
    }

    [Fact]
    public async Task SqlIndexMaintenance_UsesCommandLog_ElseJobHistory()
    {
        var runner = await RunnerAsync(FullData());

        var r = await RunAsync(runner, "sql_index_maintenance");

        var i = Json(r).GetProperty("instances")[0];
        i.GetProperty("source").GetString().Should().Be("CommandLog");
        i.GetProperty("databases")[0].GetProperty("database").GetString().Should().Be("Shop");
        i.GetProperty("databases")[0].GetProperty("seconds").GetDouble().Should().Be(660);
        i.GetProperty("slowest")[0].GetProperty("operation").GetString().Should().Be("REBUILD");
        i.GetProperty("slowest")[0].GetProperty("sizeMb").GetDouble().Should().Be(1000);
        i.GetProperty("databases")[1].GetProperty("errors").GetInt64().Should().Be(1);

        var fallback = await RunnerAsync([.. SqlStoreTests.AllKinds(T), .. SqlExtras().Where(b => b.Kind != BatchKinds.SqlCommandLog)]);
        var f = await RunAsync(fallback, "sql_index_maintenance");
        var fi = Json(f).GetProperty("instances")[0];
        fi.GetProperty("source").GetString().Should().Be("SQL Agent job history");
        fi.GetProperty("steps")[0].GetProperty("job").GetString().Should().Be("Index Maintenance");
        f.Notes.Should().Contain(n => n.Contains("No CommandLog"));
    }

    [Fact]
    public async Task SqlHeaps_AndConfig_DescribeTheInstance()
    {
        var runner = await RunnerAsync(FullData());

        var heaps = await RunAsync(runner, "sql_heaps");
        var shop = Json(heaps).GetProperty("databases").EnumerateArray().Single(d => d.GetProperty("database").GetString() == "Shop");
        shop.GetProperty("tables")[0].GetProperty("table").GetString().Should().Be("dbo.Orders");
        shop.GetProperty("tables")[0].GetProperty("forwardedPct").GetDouble().Should().Be(0);
        Json(heaps).GetProperty("databases").GetArrayLength().Should().Be(2, "Shop2's heap is known from index usage only");

        var config = await RunAsync(runner, "sql_config");
        var i = Json(config).GetProperty("instances")[0];
        i.GetProperty("settings").GetProperty("maxDop").GetInt64().Should().Be(0);
        i.GetProperty("databases").GetArrayLength().Should().Be(2);
        i.GetProperty("queryStoreAdvice").GetProperty("ruleId").GetString().Should().NotBeNullOrEmpty();
    }

    // ------------------------------------------------------------------ logs

    [Fact]
    public async Task WindowsEvents_ScheduledTasks_AndCustomLogs()
    {
        var runner = await RunnerAsync(FullData());

        var events = await RunAsync(runner, "windows_events");
        var notable = Json(events).GetProperty("notable").EnumerateArray().Select(g => g.GetProperty("category").GetString()).ToList();
        notable.Should().Equal(WindowsEventCategories.UnexpectedShutdown, WindowsEventCategories.AppCrash, WindowsEventCategories.Service);

        var tasks = await RunAsync(runner, "scheduled_tasks");
        tasks.Summary.Should().Contain("1 enabled task(s) whose last run failed");
        Json(tasks).GetProperty("tasks")[0].GetProperty("failedLast7Days").GetInt32().Should().Be(1);

        var sources = await RunAsync(runner, "custom_log");
        Json(sources).GetProperty("sources").EnumerateArray().Select(s => s.GetProperty("source").GetString()).Should().Equal("Backup", "Web");

        var backup = await RunAsync(runner, "custom_log", new CheckRequest(Source: "backup"));
        var job = Json(backup).GetProperty("jobs").EnumerateArray().Single(j => j.GetProperty("job").GetString() == "backup");
        job.GetProperty("runs").GetInt32().Should().Be(1);
        job.GetProperty("maxMinutes").GetDouble().Should().Be(1);
        (await RunAsync(runner, "custom_log", new CheckRequest(Source: "nope"))).Reason.Should().Contain("no custom log source named");
    }
}
