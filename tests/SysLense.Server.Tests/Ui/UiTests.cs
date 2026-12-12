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

    private async Task<HttpClient> StartAsync(AgentConfig? agent = null, params string[] args)
    {
        WriteServerJson(_dir.Path, agent);
        _app = ServerHost.Build([$"--SysLense:DataDirectory={_dir.Path}", "--SysLense:Ui:Authentication=None", .. args], b => b.WebHost.UseTestServer());
        await _app.StartAsync(_ct);
        return _app.GetTestClient();
    }

    [Fact]
    public async Task NoAgentInstalled_TheOverviewSaysHowToStart()
    {
        var client = await StartAsync();

        var html = await client.GetStringAsync(new Uri("/", UriKind.Relative), _ct);

        html.Should().Contain("Not collecting yet").And.Contain("not installed on this server").And.Contain("SysLense-Setup.exe")
            .And.NotContain("agent add", "there is nothing to register: the App finds the local Agent");
        html.Should().NotContain("agent-select\" value=\"local\"", "there is no server picker");
        html.Should().Contain("No data in the last 24 hours yet").And.Contain("No health check has been run yet");
    }

    [Fact]
    public async Task TheMenu_HasExactlyThePagesOfSpec7_AndTheRemovedPagesAreGone()
    {
        var client = await StartAsync();

        var html = await client.GetStringAsync(new Uri("/", UriKind.Relative), _ct);
        var nav = html[html.IndexOf("<nav", StringComparison.Ordinal)..html.IndexOf("</nav>", StringComparison.Ordinal)];
        System.Text.RegularExpressions.Regex.Matches(nav, "href=\"([^\"]*)\"").Select(m => m.Groups[1].Value)
            .Should().Equal("", "health-check", "settings");
        foreach (var removed in new[] { "/timeline", "/requests", "/sql", "/events", "/logs/wizard" })
        {
            (await client.GetAsync(new Uri(removed, UriKind.Relative), _ct)).StatusCode.Should().Be(HttpStatusCode.NotFound, removed);
        }
    }

    [Fact]
    public async Task DevToolbox_Is404_InADefaultProductionSetup()
    {
        var client = await StartAsync(null, "--environment=Production");

        foreach (var path in new[] { "/dev/toolbox", "/dev/toolbox?check=server_overview&run=true", "/DEV/Toolbox/" })
        {
            using var res = await client.GetAsync(new Uri(path, UriKind.Relative), _ct);
            res.StatusCode.Should().Be(HttpStatusCode.NotFound, path);
            (await res.Content.ReadAsStringAsync(_ct)).Should().NotContain("server_overview");
        }

        _app!.Services.GetRequiredService<SysLense.Server.Toolbox.DevToolboxGate>().Enabled.Should().BeFalse();
    }

    [Fact]
    public async Task DevToolbox_ListsEveryCheck_RunsOneFromTheQuery_AndIsNotInTheMenu()
    {
        var client = await StartAsync(null, "--SysLense:Ui:DevToolbox=true");

        var page = await client.GetStringAsync(new Uri("/dev/toolbox", UriKind.Relative), _ct);
        page.Should().Contain("<h1>Toolbox</h1>").And.Contain("value=\"server_overview\"").And.Contain("value=\"end_of_support\"").And.NotContain("id=\"result\"");

        var run = await client.GetStringAsync(new Uri("/dev/toolbox?check=find_spikes&metric=cpu&run=true", UriKind.Relative), _ct);
        run.Should().Contain("id=\"result\"").And.Contain("not available").And.Contain("No CPU data").And.Contain("&quot;available&quot;: false");

        var badTime = await client.GetStringAsync(new Uri("/dev/toolbox?check=resource_summary&from=yesterday&run=true", UriKind.Relative), _ct);
        badTime.Should().Contain("Times must look like").And.NotContain("id=\"result\"");

        var home = await client.GetStringAsync(new Uri("/", UriKind.Relative), _ct);
        home.Should().NotContain("dev/toolbox");
    }

    [Fact]
    public async Task HealthCheck_WithoutReports_OffersARun() =>
        (await (await StartAsync()).GetStringAsync(new Uri("/health-check", UriKind.Relative), _ct))
            .Should().Contain("<h1>Health check</h1>").And.Contain("Run health check").And.Contain("No health check has been run yet")
            .And.NotContain("Not available yet");

    [Fact]
    public async Task HealthCheck_RunOnAnEmptyStore_SavesAReport_ShownOnThePagesAndExported()
    {
        var client = await StartAsync();
        var runner = _app!.Services.GetRequiredService<SysLense.Server.HealthCheck.HealthCheckRunner>();
        var now = DateTime.UtcNow;

        var report = await runner.RunAsync(now.AddDays(-1), now, "manual", _ct);

        report.Coverage.Sources.Should().Contain(s => !s.Available, "nothing was collected");
        var page = await client.GetStringAsync(new Uri("/health-check/" + report.Id, UriKind.Relative), _ct);
        page.Should().Contain("Summary").And.Contain("Data coverage").And.Contain("Copy for AI").And.Contain("Export as HTML");
        (await client.GetStringAsync(new Uri("/", UriKind.Relative), _ct)).Should().Contain("Open the report");

        using var export = await client.GetAsync(new Uri($"/health-check/report/{report.Id}.html?anonymise=true", UriKind.Relative), _ct);
        export.StatusCode.Should().Be(HttpStatusCode.OK);
        export.Content.Headers.ContentType!.MediaType.Should().Be("text/html");
        var html = await export.Content.ReadAsStringAsync(_ct);
        html.Should().StartWith("<!DOCTYPE html>").And.Contain("anonymised").And.NotContain("<script");
        (await client.GetAsync(new Uri("/health-check/report/nope.html", UriKind.Relative), _ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task WindowsSignIn_IsTheDefault_PagesNeedIt_DevToolboxStays404()
    {
        // Negotiate needs Kestrel (not TestServer): a real listener on a free loopback port, no sign-in sent.
        WriteServerJson(_dir.Path, null);
        int port;
        using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        _app = ServerHost.Build([$"--SysLense:DataDirectory={_dir.Path}", $"--SysLense:Ui:Port={port}"]);
        await _app.StartAsync(_ct);
        using var handler = new HttpClientHandler { ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator };
        using var client = new HttpClient(handler) { BaseAddress = new Uri($"https://127.0.0.1:{port}/") };

        using var home = await client.GetAsync(new Uri("/", UriKind.Relative), _ct);
        home.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        home.Headers.WwwAuthenticate.Should().Contain(h => h.Scheme == "Negotiate");
        (await client.GetAsync(new Uri("/health-check/report/x.html", UriKind.Relative), _ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await client.GetAsync(new Uri("/dev/toolbox", UriKind.Relative), _ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetAsync(new Uri("/healthz", UriKind.Relative), _ct)).StatusCode.Should().Be(HttpStatusCode.OK);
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
    public async Task WithData_TheOverviewShowsTheServerAndItsLast24Hours()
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
        overview.Should().Contain(agent.Name).And.Contain("Disabled").And.Contain("WEB01").And.Contain("Last 24 hours")
            .And.Contain("tl-lane").And.Contain("CPU").And.Contain("Disk latency (all disks)").And.Contain("44.0%")
            .And.Contain("class=\"line c0\" d=\"M");
        overview.Should().NotContain("Network (all adapters)", "the Overview shows the SPEC §7 charts only");
    }

    [Fact]
    public async Task WithIisData_TheOverviewHasRequestsAndAdvice_AndTheRequestsQueryKeepsItsData()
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

        var overview = await client.GetStringAsync(new Uri("/", UriKind.Relative), _ct);
        overview.Should().Contain("IIS-CFG-001").And.Contain("IIS requests (all sites)").And.NotContain("IIS time-taken");

        var range = new TimeRange(minute.AddMinutes(-30), minute.AddMinutes(30));
        var queries = _app.Services.GetRequiredService<DashboardQueries>();
        var requests = (await queries.GetRequestsAsync(agent.Id, range, _ct))!;
        requests.Advice.Should().ContainSingle().Which.Advice.Script.Should().Contain("appcmd.exe set site");
        requests.TopUrls.Should().Contain(u => u.Url == "/Orders/GetInvoicePdf/{id}");
        requests.ServerErrors.Should().ContainSingle().Which.Client.Should().Be("203.0.113.10");
        (await queries.GetTimelineAsync(agent.Id, range, _ct))!.Lanes.Select(l => l.Title).Should().Contain(["IIS requests (all sites)", "IIS time-taken"]);
    }

    [Fact]
    public async Task WithoutIisOrSql_TheOverviewHasNoIisOrSqlCharts()
    {
        var agent = NewAgent();
        agent.Enabled = false;
        var client = await StartAsync(agent);
        var store = _app!.Services.GetRequiredService<DuckDbStore>();
        var now = DateTime.UtcNow;
        await store.IngestPageAsync(agent.Id, Page(Metrics(1, Point(MetricNames.CpuTotalPct, null, now.AddMinutes(-5), 42))), now, _ct);

        var overview = await client.GetStringAsync(new Uri("/", UriKind.Relative), _ct);
        overview.Should().Contain("Last 24 hours").And.NotContain("IIS requests").And.NotContain("SQL page life expectancy");
    }

    [Fact]
    public async Task WithSqlData_TheOverviewHasSqlChartsAndAdvice_AndTheSqlQueryKeepsItsData()
    {
        var agent = NewAgent();
        agent.Enabled = false;
        var client = await StartAsync(agent);
        var store = _app!.Services.GetRequiredService<DuckDbStore>();
        var now = DateTime.UtcNow;
        var t0 = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, DateTimeKind.Utc).AddMinutes(-30);
        await store.IngestPageAsync(agent.Id, Page(Storage.SqlStoreTests.AllKinds(t0)), now, _ct);

        var overview = await client.GetStringAsync(new Uri("/", UriKind.Relative), _ct);
        overview.Should().Contain("SQL-CFG-001").And.Contain("SQL SQLEXPRESS").And.Contain("SQL page life expectancy")
            .And.Contain("SQL Server memory (total vs target)").And.NotContain("SQL batch requests");

        var range = new TimeRange(t0.AddMinutes(-30), t0.AddMinutes(30));
        var queries = _app.Services.GetRequiredService<DashboardQueries>();
        var sql = (await queries.GetSqlAsync(agent.Id, null, range, SqlQueryOrder.Cpu, _ct))!;
        sql.QueryStoreAdvice!.Script.Should().Contain("ALTER DATABASE [Shop] SET QUERY_STORE = ON;");
        sql.Waits.Should().Contain(w => w.WaitType == "PAGEIOLATCH_SH");
        sql.TopQueries.Should().Contain(q => q.Text == "SELECT * FROM dbo.Orders WHERE CustomerId = ?");
        sql.Blocking.Should().NotBeEmpty();
        sql.JobRuns.Should().Contain(r => r.Run.JobName == "Nightly Recalc");
        (await queries.GetTimelineAsync(agent.Id, range, _ct))!.Lanes.Select(l => l.Title).Should().Contain("SQL batch requests");
    }

    [Fact]
    public async Task WithLogData_TheOverviewHasHints_AndTheEventsQueryKeepsItsData()
    {
        var agent = NewAgent();
        agent.Enabled = false;
        var client = await StartAsync(agent);
        var store = _app!.Services.GetRequiredService<DuckDbStore>();
        var now = DateTime.UtcNow;
        var t0 = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, DateTimeKind.Utc).AddMinutes(-30);
        await store.IngestPageAsync(agent.Id, Page(Storage.LogsStoreTests.AllKinds(t0)), now, _ct);

        var overview = await client.GetStringAsync(new Uri("/", UriKind.Relative), _ct);
        overview.Should().Contain("1 unexpected shutdown(s)").And.Contain("error event(s)").And.Contain(@"Task \Backups\Nightly</span> last run failed: Exit code 1");

        var range = new TimeRange(t0.AddMinutes(-90), t0.AddMinutes(30));
        var queries = _app.Services.GetRequiredService<DashboardQueries>();
        var events = (await queries.GetEventsAsync(agent.Id, range, null, false, null, _ct))!;
        events.Events.Should().Contain(e => e.Message!.Contains("message 5000"));
        events.FailingTasks.Should().Contain(t => t.Path == @"\Backups\Nightly");
        events.LogEntries.Concat(events.JobEvents).Should().Contain(e => e.Message.Contains("Unhandled exception"));
        events.JobRuns.Should().NotBeEmpty();

        var serviceErrors = (await queries.GetEventsAsync(agent.Id, range, "service", true, null, _ct))!;
        serviceErrors.Events.Select(e => e.Message).Should().Contain(m => m!.Contains("message 101"))
            .And.NotContain(m => m!.Contains("message 102") || m!.Contains("message 5000"));
        var backup = (await queries.GetEventsAsync(agent.Id, range, null, false, "backup", _ct))!;
        backup.LogEntries.Concat(backup.JobEvents).Should().Contain(e => e.Message.StartsWith("Upload failed", StringComparison.Ordinal))
            .And.NotContain(e => e.Message.Contains("Unhandled exception"));
        (await queries.GetTimelineAsync(agent.Id, range, _ct))!.Lanes.Select(l => l.Title).Should().Contain("Errors (Windows event log, application logs)");
    }

    [Fact]
    public async Task Settings_HostsTheLogSourceEditorWithOnlyGenericPresets()
    {
        var client = await StartAsync(NewAgent());

        var html = await client.GetStringAsync(new Uri("/settings", UriKind.Relative), _ct);
        html.Should().Contain("<h1>Settings</h1>").And.Contain("Custom log sources").And.Contain("1. Sample lines")
            .And.Contain("3. Jobs and events (optional)").And.Contain("5. Save to the Agent").And.Contain("Save source")
            .And.Contain("Data kept").And.Contain("Copy script").And.Contain("GRANT VIEW SERVER STATE TO [NT SERVICE\\SysLenseAgent]");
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
