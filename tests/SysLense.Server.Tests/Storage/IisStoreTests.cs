using SysLense.Agent.Collectors;
using SysLense.Agent.Configuration;
using SysLense.Agent.Storage;
using SysLense.Contracts;
using SysLense.Contracts.Api;
using SysLense.Contracts.Payloads;
using SysLense.Core.Timeline;
using SysLense.Server.Dashboard;
using SysLense.Server.Storage;
using SysLense.Server.Tests.Support;
using static SysLense.Server.Tests.Support.TestData;

namespace SysLense.Server.Tests.Storage;

/// <summary>
/// The IIS data path end to end: the real agent collector reads the fixture logs into its SQLite buffer, the
/// server ingests that buffer into DuckDB, and the Requests queries answer from it.
/// </summary>
public sealed class IisStoreTests : IDisposable
{
    private const string AgentId = "0123456789abcdef0123456789abcdef";
    private static readonly DateTime CollectedAt = new(2025, 11, 26, 1, 0, 0, DateTimeKind.Utc);
    private static readonly TimeRange Window = new(new DateTime(2025, 11, 25, 0, 0, 0, DateTimeKind.Utc), CollectedAt.AddHours(1));
    private readonly TempDirectory _dir = new();
    private readonly DuckDbStore _store;
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    public IisStoreTests() => _store = Store(_dir);

    public void Dispose()
    {
        _store.Dispose();
        _dir.Dispose();
    }

    private async Task CollectFixturesAsync()
    {
        var logs = Path.Combine(_dir.Path, "logs");
        foreach (var site in new[] { "W3SVC1", "W3SVC2" })
        {
            var target = Path.Combine(logs, site);
            Directory.CreateDirectory(target);
            foreach (var f in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "fixtures", "iis", site)))
            {
                var dest = Path.Combine(target, Path.GetFileName(f));
                File.Copy(f, dest);
                File.SetLastWriteTimeUtc(dest, CollectedAt.AddMinutes(-30));
            }
        }

        var config = _dir.File("applicationHost.config");
        await File.WriteAllTextAsync(config, (await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "fixtures", "iis", "applicationHost.config"), _ct))
            .Replace("%SYSLENSE_LOGROOT%", logs, StringComparison.Ordinal), _ct);

        var options = new AgentOptions();
        options.Collectors.Iis.ConfigPath = config;
        using var buffer = new SqliteBatchStore(_dir.File("agent.db"), TimeSpan.FromDays(14), 1L << 30);
        var collector = new IisCollector(buffer, Microsoft.Extensions.Options.Options.Create(options));
        await collector.CollectAsync(new CollectorContext(CollectedAt), _ct);

        var page = await buffer.ReadAsync(0, null, 1000, _ct);
        var items = page.Items.Select(b => Raw(b.Cursor, b.Kind, b.PayloadJson)).ToArray();
        var result = await _store.IngestPageAsync(AgentId, Page(items), CollectedAt, _ct);
        result.Ingested.Should().Be(items.Length, "every IIS kind maps to a table");
    }

    [Fact]
    public async Task Totals_CountEveryParsedLine()
    {
        await CollectFixturesAsync();
        var minutes = await _store.GetIisMinuteTotalsAsync(AgentId, Window, _ct);

        minutes.Sum(m => m.Count).Should().Be(15);
        minutes.Sum(m => m.ServerErrors).Should().Be(1);
        DashboardQueries.Totals(minutes).P95MaxMs.Should().Be(6120);
    }

    [Fact]
    public async Task TopUrls_AreRankedByTotalTime()
    {
        await CollectFixturesAsync();
        var urls = await _store.GetIisTopUrlsAsync(AgentId, Window, 10, _ct);

        var top = urls[0];
        top.Url.Should().Be("/Report/GetReportDetail");
        top.Count.Should().Be(2);
        top.TimeSumMs.Should().Be(5210 + 6120);
        top.AvgMs.Should().Be((5210 + 6120) / 2.0);
        top.BytesSent.Should().BeNull("sc-bytes was not logged before 11:00");
        urls.Should().Contain(u => u.Url == "/Orders/GetInvoicePdf/{id}" && u.Count == 2);
    }

    [Fact]
    public async Task Clients_ShowWhoCalledWhat_AndScannersStandOut()
    {
        await CollectFixturesAsync();
        var byRequests = await _store.GetIisTopClientsAsync(AgentId, Window, IisClientOrder.Requests, 10, _ct);
        byRequests.Should().Contain(c => c.Client == "192.0.2.44" && c.Count == 3, "the forwarded address, not the proxy, is the client");
        byRequests.Should().NotContain(c => c.Client == "10.0.0.1");

        var byTime = await _store.GetIisTopClientsAsync(AgentId, Window, IisClientOrder.Time, 1, _ct);
        byTime.Single().Client.Should().Be("203.0.113.10");
        byTime.Single().TopUrls.Should().Equal(new IisUrlCount("/Report/GetReportDetail", 2));

        var scanners = await _store.GetIisTopClientsAsync(AgentId, Window, IisClientOrder.NotFound, 1, _ct);
        scanners.Single().Should().Match<IisClientSummary>(c => c.Client == "203.0.113.66" && c.Status404 == 2);
        scanners.Single().TopUrls.Select(u => u.Url).Should().BeEquivalentTo("/backup.zip", "/.env");
    }

    [Fact]
    public async Task Samples_AreRedacted_AndFilterable()
    {
        await CollectFixturesAsync();
        var slowest = await _store.GetIisSamplesAsync(AgentId, Window, IisSampleFilter.Slowest, 3, _ct);
        slowest.Select(s => s.TimeTakenMs).Should().Equal(6120, 5210, 2800);
        slowest[0].UriQuery.Should().BeNull("query strings are dropped unless allow-listed");
        slowest[0].Reasons.Should().Contain(IisSampleReasons.Slow);

        var errors = await _store.GetIisSamplesAsync(AgentId, Window, IisSampleFilter.ServerErrors, 10, _ct);
        errors.Should().ContainSingle().Which.UriStem.Should().Be("/api/Users/{email}/save");
    }

    [Fact]
    public async Task SitesSnapshot_DrivesTheIisCfg001Advice()
    {
        await CollectFixturesAsync();
        var sites = await _store.GetLatestIisSitesAsync(AgentId, _ct);

        sites!.IisInstalled.Should().BeTrue();
        sites.Sites.Should().HaveCount(5);
        var advice = DashboardQueries.Advice(sites);
        advice.Should().ContainSingle().Which.Site.Name.Should().Be("Default Web Site");
        advice[0].Advice.Script.Should().Contain("/site.name:\"Default Web Site\"").And.Contain("BytesSent,BytesRecv");
    }

    [Fact]
    public async Task SplitMinutes_FromAnAgentRestart_AreSummed()
    {
        var minute = new DateTime(2025, 11, 25, 10, 0, 0, DateTimeKind.Utc);
        IisRequestAggregate Row(int count, double p95) =>
            new(1, "", null, minute, count, count, 0, 0, 0, 100, p95, p95, 100.0 * count, null, null);
        await _store.IngestPageAsync(AgentId, Page(
            Item(1, BatchKinds.IisRequests, new IisRequestsPayload([Row(10, 300)]), ContractsJsonContext.Default.IisRequestsPayload),
            Item(2, BatchKinds.IisRequests, new IisRequestsPayload([Row(30, 900)]), ContractsJsonContext.Default.IisRequestsPayload)), Now, _ct);

        var total = (await _store.GetIisMinuteTotalsAsync(AgentId, Window, _ct)).Single();
        total.Count.Should().Be(40);
        total.TimeSumMs.Should().Be(4000);
        total.P95Ms.Should().Be(900, "the merged p95 is the conservative maximum");
    }

    [Fact]
    public async Task Retention_DropsSamplesAndClientsEarly_ButKeepsAggregates()
    {
        await CollectFixturesAsync();
        await _store.ApplyRetentionAsync(CollectedAt.AddDays(40), metricsDays: 396, rawSamplesDays: 30, unknownDays: 90, queryStatsDays: 90, _ct);

        (await _store.CountAsync("iis_samples", AgentId, _ct)).Should().Be(0);
        (await _store.CountAsync("iis_clients", AgentId, _ct)).Should().Be(0, "client addresses are personal data");
        (await _store.CountAsync("iis_requests", AgentId, _ct)).Should().BeGreaterThan(0);
        (await _store.CountAsync("iis_sites", AgentId, _ct)).Should().Be(1);
    }

    [Fact]
    public async Task UnreadablePayloads_AreKeptRaw()
    {
        var result = await _store.IngestPageAsync(AgentId, Page(Raw(1, BatchKinds.IisRequests, """{"rows":"nope"}""")), Now, _ct);
        result.Invalid.Should().Be(1);
        (await _store.CountAsync("raw_batches", AgentId, _ct)).Should().Be(1);
    }
}
