using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using SysLense.Contracts;
using SysLense.Contracts.Payloads;
using SysLense.Core.Logs;
using SysLense.Core.Timeline;
using SysLense.Server.Cli;
using SysLense.Server.Components.Charts;
using SysLense.Server.Configuration;
using SysLense.Server.Dashboard;
using SysLense.Server.Hosting;
using SysLense.Server.Storage;
using SysLense.Server.Tests.Support;
using static SysLense.Server.Tests.Support.TestData;

namespace SysLense.Server.Tests.Ui;

public class ChartGeometryTests
{
    private static readonly DateTime T0 = new(2025, 11, 25, 10, 0, 0, DateTimeKind.Utc);
    private static readonly TimeRange Range = new(T0, T0.AddMinutes(10));
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    private static SeriesPoint P(int minute, double avg, double min = double.NaN, double max = double.NaN) =>
        new(T0.AddMinutes(minute), avg, double.IsNaN(min) ? avg : min, double.IsNaN(max) ? avg : max);

    [Fact]
    public void LinePath_PlacesPointsAtBucketCentres_WithYFromTheTop()
    {
        ChartGeometry.LinePath([P(0, 0), P(1, 50)], Range, Minute, yMax: 100, height: 100).Should().Be("M50 100 L150 50");
    }

    [Fact]
    public void LinePath_BreaksAtGaps_AndMarksLonePoints()
    {
        var path = ChartGeometry.LinePath([P(0, 10), P(1, 10), P(6, 10)], Range, Minute, 100, 100);
        path.Should().Be("M50 90 L150 90 M650 90 h2");
    }

    [Fact]
    public void LinePath_SkipsNonFiniteValues() =>
        ChartGeometry.LinePath([P(0, double.PositiveInfinity), P(1, 10)], Range, Minute, 100, 100).Should().Be("M150 90 h2");

    [Fact]
    public void BandPath_OutlinesMaxThenMinBack() =>
        ChartGeometry.BandPath([P(0, 50, 40, 60), P(1, 50, 30, 70)], Range, Minute, 100, 100)
            .Should().Be("M50 40 L150 30 L150 70 L50 60 Z");

    [Fact]
    public void Y_ClipsFarOutOfRangeValues()
    {
        ChartGeometry.Y(500, 100, 100).Should().BeApproximately(-2, 1e-9);
        ChartGeometry.Y(-5, 100, 100).Should().Be(100);
        ChartGeometry.Y(5, 0, 100).Should().Be(100);
    }

    [Fact]
    public void At_FindsTheBucketContainingATime_OrNothingInAGap()
    {
        var points = new[] { P(0, 1), P(1, 2), P(5, 3) };
        ChartGeometry.At(points, T0.AddSeconds(90), Minute)!.Avg.Should().Be(2);
        ChartGeometry.At(points, T0.AddMinutes(3), Minute).Should().BeNull();
        ChartGeometry.At(points, T0.AddMinutes(-1), Minute).Should().BeNull();
        ChartGeometry.At([], T0, Minute).Should().BeNull();
    }

    [Fact]
    public void Formatting_IsCultureInvariant()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            ChartGeometry.F(12.345).Should().Be("12.35");
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }
}

public class DashboardMergeTests
{
    private static readonly DateTime T0 = new(2025, 11, 25, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void MergeSum_AddsMatchingBuckets_AndKeepsUnmatchedOnes()
    {
        var a = new[] { new SeriesPoint(T0, 1, 1, 1), new SeriesPoint(T0.AddMinutes(1), 2, 2, 2) };
        var b = new[] { new SeriesPoint(T0.AddMinutes(1), 10, 5, 20), new SeriesPoint(T0.AddMinutes(2), 3, 3, 3) };

        DashboardQueries.MergeSum(a, b).Should().Equal(
            new SeriesPoint(T0, 1, 1, 1), new SeriesPoint(T0.AddMinutes(1), 12, 7, 22), new SeriesPoint(T0.AddMinutes(2), 3, 3, 3));
    }

    [Fact]
    public void MergeMax_TakesThePointwiseMaximum() =>
        DashboardQueries.MergeMax([new SeriesPoint(T0, 1, 0, 9)], [new SeriesPoint(T0, 4, 2, 5)])
            .Should().Equal(new SeriesPoint(T0, 4, 2, 9));
}

/// <summary>The whole host (DI, configuration, DuckDB, Blazor) rendering pages over an in-memory server.</summary>
public sealed class UiSmokeTests : IAsyncDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private WebApplication? _app;

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }

        _dir.Dispose();
    }

    private async Task<HttpClient> StartAsync(AgentConfig? agent = null)
    {
        WriteServerJson(_dir.Path, agent);
        _app = ServerHost.Build([$"--SysLense:DataDirectory={_dir.Path}"], b => b.WebHost.UseTestServer());
        await _app.StartAsync(_ct);
        return _app.GetTestClient();
    }

    [Fact]
    public async Task NoAgentInstalled_TheOverviewSaysHowToStart()
    {
        var client = await StartAsync();

        var html = await client.GetStringAsync(new Uri("/", UriKind.Relative), _ct);

        html.Should().Contain("Not collecting yet").And.Contain("not installed on this server").And.Contain("syslense-agent install")
            .And.NotContain("agent add", "there is nothing to register: the App finds the local Agent");
        html.Should().NotContain("agent-select\" value=\"local\"", "there is no server picker");
        (await client.GetStringAsync(new Uri("/timeline", UriKind.Relative), _ct)).Should().Contain("<h1>Timeline</h1>");
    }

    [Fact]
    public async Task Pages_SendSecurityHeaders_AndReferenceOnlyLocalAssets()
    {
        var client = await StartAsync();

        using var res = await client.GetAsync(new Uri("/", UriKind.Relative), _ct);
        var html = await res.Content.ReadAsStringAsync(_ct);

        res.StatusCode.Should().Be(HttpStatusCode.OK);
        res.Headers.GetValues("Content-Security-Policy").Single().Should().Contain("default-src 'self'");
        res.Headers.GetValues("X-Frame-Options").Single().Should().Be("DENY");
        System.Text.RegularExpressions.Regex.IsMatch(html, "(src|href)=\"(https?:)?//").Should().BeFalse("no asset may come from another origin");
        (await client.GetAsync(new Uri("/js/timeline.js", UriKind.Relative), _ct)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task UnknownPaths_Are404() =>
        (await (await StartAsync()).GetAsync(new Uri("/nope", UriKind.Relative), _ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);

    [Fact]
    public async Task WithData_OverviewAndTimelineRenderTheAgent()
    {
        // Disabled: the host's real scheduler must not race this test by recording pull failures for the fake agent.
        var agent = NewAgent();
        agent.Enabled = false;
        var client = await StartAsync(agent);
        var store = _app!.Services.GetRequiredService<DuckDbStore>();
        var now = DateTime.UtcNow;
        var minute = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, DateTimeKind.Utc).AddMinutes(-5);
        await store.IngestPageAsync(agent.Id, Page(
            Metrics(1, Point(MetricNames.CpuTotalPct, null, minute, 42), Point(MetricNames.CpuTotalPct, null, minute.AddMinutes(1), 44)),
            Item(2, BatchKinds.HostSnapshot, Host(minute), ContractsJsonContext.Default.HostSnapshotPayload)), now, _ct);
        await store.RecordAttemptAsync(agent.Id, now, null, _ct);

        var overview = await client.GetStringAsync(new Uri("/", UriKind.Relative), _ct);
        overview.Should().Contain(agent.Name).And.Contain("Disabled").And.Contain("WEB01").And.Contain("44.0%");

        var from = minute.AddMinutes(-30).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var to = minute.AddMinutes(30).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var timeline = await client.GetStringAsync(new Uri($"/timeline?agent={agent.Id}&from={from}&to={to}&tz=utc", UriKind.Relative), _ct);
        timeline.Should().Contain("tl-lane").And.Contain("CPU").And.Contain("Network").And.Contain("class=\"line c0\" d=\"M");
        timeline.Should().Contain("UTC");
    }

    [Fact]
    public async Task WithIisData_RequestsPageAndTimelineLanesRender()
    {
        var agent = NewAgent();
        agent.Enabled = false;
        var client = await StartAsync(agent);
        var store = _app!.Services.GetRequiredService<DuckDbStore>();
        var now = DateTime.UtcNow;
        var minute = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, DateTimeKind.Utc).AddMinutes(-5);
        IReadOnlyList<string> defaults = [.. IisLogFields.FlagsToFields(IisLogFields.DefaultFlags)];
        var sites = new IisSitesPayload(now, true,
            [new IisSiteInfo(1, "Default Web Site", @"C:\inetpub\logs\LogFiles\W3SVC1", "W3C", true, defaults, defaults,
                IisLogFields.MissingUseful(defaults), "u_ex251125.log", now, 0, 10, 0, null)], null);
        await store.IngestPageAsync(agent.Id, Page(
            Item(1, BatchKinds.IisRequests, new IisRequestsPayload(
            [
                new(1, "", null, minute, 120, 118, 0, 0, 2, 50, 400, 900, 6000, null, null),
                new(1, "GET", "/Orders/GetInvoicePdf/{id}", minute, 120, 118, 0, 0, 2, 50, 400, 900, 6000, null, null),
            ]), ContractsJsonContext.Default.IisRequestsPayload),
            Item(2, BatchKinds.IisSamples, new IisSamplesPayload(
            [
                new(minute.AddSeconds(5), 1, "GET", "/Orders/GetInvoicePdf/{id}", null, null, 500, 0, 0, 900, null, null, "203.0.113.10", null, "Mozilla/5.0", [IisSampleReasons.ServerError]),
            ]), ContractsJsonContext.Default.IisSamplesPayload),
            Item(3, BatchKinds.IisSites, sites, ContractsJsonContext.Default.IisSitesPayload)), now, _ct);

        var requests = await client.GetStringAsync(new Uri($"/requests?agent={agent.Id}&tz=utc", UriKind.Relative), _ct);
        requests.Should().Contain("IIS-CFG-001").And.Contain("appcmd.exe set site").And.Contain("/Orders/GetInvoicePdf/{id}")
            .And.Contain("203.0.113.10").And.Contain("Recent server errors");

        (await client.GetStringAsync(new Uri("/", UriKind.Relative), _ct)).Should().Contain("IIS-CFG-001");

        var from = TimeRangeQuery.Format(minute.AddMinutes(-30));
        var to = TimeRangeQuery.Format(minute.AddMinutes(30));
        var timeline = await client.GetStringAsync(new Uri($"/timeline?agent={agent.Id}&from={from}&to={to}&tz=utc", UriKind.Relative), _ct);
        timeline.Should().Contain("IIS requests").And.Contain("IIS time-taken");
    }

    [Fact]
    public async Task WithoutIis_TheTimelineHasNoIisLanes()
    {
        var agent = NewAgent();
        agent.Enabled = false;
        var client = await StartAsync(agent);
        var timeline = await client.GetStringAsync(new Uri($"/timeline?agent={agent.Id}", UriKind.Relative), _ct);
        timeline.Should().NotContain("IIS requests");
        (await client.GetStringAsync(new Uri($"/requests?agent={agent.Id}", UriKind.Relative), _ct)).Should().Contain("No IIS data");
    }

    [Fact]
    public async Task WithSqlData_SqlPageOverviewAndTimelineRender()
    {
        var agent = NewAgent();
        agent.Enabled = false;
        var client = await StartAsync(agent);
        var store = _app!.Services.GetRequiredService<DuckDbStore>();
        var now = DateTime.UtcNow;
        var t0 = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, DateTimeKind.Utc).AddMinutes(-30);
        await store.IngestPageAsync(agent.Id, Page(Storage.SqlStoreTests.AllKinds(t0)), now, _ct);

        var sql = await client.GetStringAsync(new Uri($"/sql?agent={agent.Id}&tz=utc", UriKind.Relative), _ct);
        sql.Should().Contain("SQL-CFG-001").And.Contain("ALTER DATABASE [Shop] SET QUERY_STORE = ON;").And.Contain("PAGEIOLATCH_SH")
            .And.Contain("SELECT * FROM dbo.Orders WHERE CustomerId = ?").And.Contain("head blocker").And.Contain("Nightly Recalc")
            .And.Contain("Only shared memory is enabled.").And.Contain("Temp_Test1").And.Contain("Shop2").And.Contain("not set")
            .And.Contain("I/O requests taking longer");

        var overview = await client.GetStringAsync(new Uri("/", UriKind.Relative), _ct);
        overview.Should().Contain("SQL-CFG-001").And.Contain("SQL SQLEXPRESS");

        var from = TimeRangeQuery.Format(t0.AddMinutes(-30));
        var to = TimeRangeQuery.Format(t0.AddMinutes(30));
        var timeline = await client.GetStringAsync(new Uri($"/timeline?agent={agent.Id}&from={from}&to={to}&tz=utc", UriKind.Relative), _ct);
        timeline.Should().Contain("SQL page life expectancy").And.Contain("SQL batch requests").And.Contain("SQL Server memory");
    }

    [Fact]
    public async Task WithoutSql_TheSqlPageExplainsHowToStart()
    {
        var agent = NewAgent();
        agent.Enabled = false;
        var client = await StartAsync(agent);

        (await client.GetStringAsync(new Uri($"/sql?agent={agent.Id}", UriKind.Relative), _ct)).Should().Contain("No SQL Server data").And.Contain("sql-setup");
        (await client.GetStringAsync(new Uri($"/timeline?agent={agent.Id}", UriKind.Relative), _ct)).Should().NotContain("SQL page life expectancy");
    }

    [Fact]
    public async Task WithLogData_EventsPageOverviewHintsAndTheErrorsLaneRender()
    {
        var agent = NewAgent();
        agent.Enabled = false;
        var client = await StartAsync(agent);
        var store = _app!.Services.GetRequiredService<DuckDbStore>();
        var now = DateTime.UtcNow;
        var t0 = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, DateTimeKind.Utc).AddMinutes(-30);
        await store.IngestPageAsync(agent.Id, Page(Storage.LogsStoreTests.AllKinds(t0)), now, _ct);
        var from = TimeRangeQuery.Format(t0.AddMinutes(-90));
        var to = TimeRangeQuery.Format(t0.AddMinutes(30));

        var events = await client.GetStringAsync(new Uri($"/events?agent={agent.Id}&from={from}&to={to}&tz=utc", UriKind.Relative), _ct);
        events.Should().Contain("Windows event log").And.Contain("message 5000").And.Contain(@"\Backups\Nightly").And.Contain("Exit code 1")
            .And.Contain("Daily at 04:00").And.Contain("Generic").And.Contain("upload failed").And.Contain("Unhandled exception")
            .And.Contain("<h3>Jobs</h3>").And.Contain("Shop.7z").And.Contain(AppLogJobs.Succeeded);

        var serviceErrors = await client.GetStringAsync(
            new Uri($"/events?agent={agent.Id}&from={from}&to={to}&tz=utc&category=service&errors=1", UriKind.Relative), _ct);
        serviceErrors.Should().Contain("message 101").And.NotContain("message 102").And.NotContain("message 5000");
        (await client.GetStringAsync(new Uri($"/events?agent={agent.Id}&from={from}&to={to}&tz=utc&source=backup", UriKind.Relative), _ct))
            .Should().Contain("Showing entries of <b>Backup</b> only").And.Contain("upload failed").And.NotContain("Unhandled exception");

        var overview = await client.GetStringAsync(new Uri("/", UriKind.Relative), _ct);
        overview.Should().Contain("1 unexpected shutdown(s)").And.Contain("error event(s)").And.Contain(@"Task \Backups\Nightly</a> last run failed: Exit code 1");

        var timeline = await client.GetStringAsync(new Uri($"/timeline?agent={agent.Id}&from={from}&to={to}&tz=utc", UriKind.Relative), _ct);
        timeline.Should().Contain("Errors (Windows event log, application logs)");
    }

    [Fact]
    public async Task WithoutLogData_TheEventsPageExplainsHowToStart()
    {
        var agent = NewAgent();
        agent.Enabled = false;
        var client = await StartAsync(agent);

        (await client.GetStringAsync(new Uri($"/events?agent={agent.Id}", UriKind.Relative), _ct)).Should().Contain("No Windows events, scheduled tasks or application logs")
            .And.Contain("applog-test");
        (await client.GetStringAsync(new Uri($"/timeline?agent={agent.Id}", UriKind.Relative), _ct)).Should().NotContain("Errors (Windows event log");
        (await client.GetStringAsync(new Uri("/", UriKind.Relative), _ct)).Should().Contain("Events &amp; logs");
    }

    [Fact]
    public async Task LogWizard_RendersEveryStepAndOnlyGenericPresets()
    {
        var client = await StartAsync(NewAgent());

        var html = await client.GetStringAsync(new Uri("/logs/wizard", UriKind.Relative), _ct);
        html.Should().Contain("Log source wizard").And.Contain("1. Sample lines").And.Contain("3. Jobs and events (optional)")
            .And.Contain("applog-add --file source.json").And.Contain("href=\"logs/wizard\"", "the menu links to the wizard");
        foreach (var preset in AppLogFormat.Presets.Keys)
        {
            html.Should().Contain($"<option value=\"{preset}\"");
        }
    }

    [Fact]
    public async Task InvalidConfiguration_StopsStartup_WithTheReason()
    {
        var act = () => ServerHost.Build([$"--SysLense:DataDirectory={_dir.Path}", "--SysLense:Ui:BindAddress=0.0.0.0"],
            b => b.WebHost.UseTestServer());

        act.Should().Throw<Microsoft.Extensions.Options.OptionsValidationException>().Which.Failures.Should().Contain(f => f.Contains("loopback"));
    }

    [Fact]
    public async Task AnAgentInstalledLater_IsFoundWhileRunning()
    {
        await StartAsync();
        var queries = _app!.Services.GetRequiredService<DashboardQueries>();
        queries.Local.Problem.Should().Contain("not installed");

        // What 'syslense-agent install' writes; importing stays off so the test does not try to connect.
        var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(ServerPaths.ConfigFile(_dir.Path)))!;
        root["SysLense"]!["Agent"]!["Enabled"] = false;
        File.WriteAllText(ServerPaths.ConfigFile(_dir.Path), root.ToJsonString());
        File.WriteAllText(Path.Combine(_dir.Path, "agent.json"),
            $$"""{ "SysLense": { "Api": { "Port": 7450, "CertificateThumbprint": "{{new string('B', 40)}}", "LocalApiKeyProtected": "AQID" } } }""");

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while ((queries.Local.Problem is not null || queries.Agent.Enabled) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100, _ct);
        }

        queries.Local.Problem.Should().BeNull();
        queries.Agent.Url.Should().Be("https://127.0.0.1:7450");
        queries.Agent.CertificateThumbprint.Should().Be(new string('B', 40));
    }
}
