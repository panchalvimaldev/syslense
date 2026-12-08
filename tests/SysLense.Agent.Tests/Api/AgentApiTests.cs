using System.IO.Compression;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using SysLense.Agent.Api;
using SysLense.Agent.Collectors;
using SysLense.Agent.Configuration;
using SysLense.Agent.Storage;
using SysLense.Agent.Tests.Support;
using SysLense.Contracts;
using SysLense.Contracts.Api;
using SysLense.Contracts.Payloads;

namespace SysLense.Agent.Tests.Api;

public sealed class AgentApiTests : IAsyncDisposable
{
    private const string Key = "test-key-0123456789";
    private static readonly DateTime Now = new(2025, 11, 25, 10, 30, 0, DateTimeKind.Utc);
    private readonly TempDirectory _dir = new();
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private WebApplication? _app;
    private SqliteBatchStore? _store;

    private async Task<HttpClient> StartAsync(Action<AgentOptions>? configure = null)
    {
        void Apply(AgentOptions o)
        {
            o.Api.ApiKeySha256 = ApiKey.Hash(Key);
            configure?.Invoke(o);
        }

        var options = new AgentOptions();
        Apply(options);

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddOptions<AgentOptions>().Configure(Apply);
        _store = new SqliteBatchStore(_dir.File("agent.db"), TimeSpan.FromDays(14), 1L << 30);
        builder.Services.AddSingleton<IBatchStore>(_store);
        builder.Services.AddSingleton<StorageHealthState>();
        builder.Services.AddSingleton<CollectorHealthRegistry>();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddAgentApi(options);

        _app = builder.Build();
        _app.UseAgentApi();
        await _app.StartAsync(_ct);
        return _app.GetTestClient();
    }

    private static HttpRequestMessage Get(string url, string? key = Key)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (key is not null)
        {
            req.Headers.Add(ApiKey.HeaderName, key);
        }

        return req;
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }

        _store?.Dispose();
        _dir.Dispose();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("wrong")]
    public async Task MissingOrWrongKey_Is401_ForEveryPath(string? key)
    {
        var client = await StartAsync();

        foreach (var path in new[] { "/v1/health", "/v1/batches", "/does-not-exist" })
        {
            using var res = await client.SendAsync(Get(path, key), _ct);
            res.StatusCode.Should().Be(HttpStatusCode.Unauthorized, path);
        }
    }

    [Fact]
    public async Task NoKeyConfigured_RefusesEverything()
    {
        var client = await StartAsync(o => o.Api.ApiKeySha256 = null);

        using var res = await client.SendAsync(Get("/v1/health"), _ct);

        res.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Health_ReturnsContractDocument()
    {
        var client = await StartAsync();
        await _store!.AppendAsync("perf.counters", Now, "{}", _ct);

        using var res = await client.SendAsync(Get("/v1/health"), _ct);

        res.StatusCode.Should().Be(HttpStatusCode.OK);
        var health = JsonSerializer.Deserialize(await res.Content.ReadAsStringAsync(_ct), ContractsJsonContext.Default.AgentHealth)!;
        health.ContractVersion.Should().Be(ContractVersion.Current);
        health.MachineName.Should().Be(Environment.MachineName);
        health.Storage.Ok.Should().BeTrue();
        health.Storage.BatchCount.Should().Be(1);
        health.Storage.RetentionDays.Should().Be(14);
        health.Footprint.WorkingSetBytes.Should().BePositive();
    }

    [Fact]
    public async Task Batches_PageThroughWithCursors_AndDeserializeWithTheContract()
    {
        var client = await StartAsync();
        var points = new MetricsPayload([new MetricPoint(MetricNames.CpuTotalPct, null, Now, 50, 10, 90, 12)]);
        for (var i = 0; i < 3; i++)
        {
            await _store!.AppendAsync(BatchKinds.PerfCounters, Now, points, ContractsJsonContext.Default.MetricsPayload, _ct);
        }

        using var res1 = await client.SendAsync(Get("/v1/batches?since=0&limit=2"), _ct);
        res1.StatusCode.Should().Be(HttpStatusCode.OK);
        var page1 = JsonSerializer.Deserialize(await res1.Content.ReadAsStringAsync(_ct), ContractsJsonContext.Default.BatchPage)!;
        page1.Items.Should().HaveCount(2);
        page1.HasMore.Should().BeTrue();
        page1.NextCursor.Should().Be(2);
        page1.LatestCursor.Should().Be(3);
        page1.Items[0].CreatedUtc.Should().Be(Now);
        var payload = page1.Items[0].Payload.Deserialize(ContractsJsonContext.Default.MetricsPayload)!;
        payload.Points.Single().Max.Should().Be(90);

        using var res2 = await client.SendAsync(Get($"/v1/batches?since={page1.NextCursor}&limit=2"), _ct);
        var page2 = JsonSerializer.Deserialize(await res2.Content.ReadAsStringAsync(_ct), ContractsJsonContext.Default.BatchPage)!;
        page2.Items.Should().ContainSingle().Which.Cursor.Should().Be(3);
        page2.HasMore.Should().BeFalse();

        using var res3 = await client.SendAsync(Get("/v1/batches?since=3"), _ct);
        var page3 = JsonSerializer.Deserialize(await res3.Content.ReadAsStringAsync(_ct), ContractsJsonContext.Default.BatchPage)!;
        page3.Items.Should().BeEmpty();
        page3.NextCursor.Should().Be(3, "an empty page keeps the caller's cursor");
    }

    [Fact]
    public async Task Batches_FilterByKinds()
    {
        var client = await StartAsync();
        await _store!.AppendAsync(BatchKinds.PerfCounters, Now, "{}", _ct);
        await _store.AppendAsync(BatchKinds.HostSnapshot, Now, "{}", _ct);

        using var res = await client.SendAsync(Get("/v1/batches?kinds=host.snapshot"), _ct);

        var page = JsonSerializer.Deserialize(await res.Content.ReadAsStringAsync(_ct), ContractsJsonContext.Default.BatchPage)!;
        page.Items.Should().ContainSingle().Which.Kind.Should().Be(BatchKinds.HostSnapshot);
    }

    [Theory]
    [InlineData("since=-1")]
    [InlineData("since=abc")]
    [InlineData("limit=0")]
    [InlineData("limit=999999")]
    [InlineData("kinds=PERF")]
    [InlineData("kinds=a;drop")]
    public async Task Batches_RejectInvalidQueries(string query)
    {
        var client = await StartAsync();

        using var res = await client.SendAsync(Get("/v1/batches?" + query), _ct);

        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Batches_AreGzipped_WhenAccepted()
    {
        var client = await StartAsync();
        await _store!.AppendAsync(BatchKinds.PerfCounters, Now, "{\"x\":\"" + new string('a', 4000) + "\"}", _ct);
        var req = Get("/v1/batches");
        req.Headers.AcceptEncoding.ParseAdd("gzip");

        using var res = await client.SendAsync(req, _ct);

        res.Content.Headers.ContentEncoding.Should().Contain("gzip");
        await using var gz = new GZipStream(await res.Content.ReadAsStreamAsync(_ct), CompressionMode.Decompress);
        var page = await JsonSerializer.DeserializeAsync(gz, ContractsJsonContext.Default.BatchPage, _ct);
        page!.Items.Should().ContainSingle();
    }

    [Fact]
    public async Task RateLimit_Returns429()
    {
        var client = await StartAsync(o => o.Api.RequestsPerMinute = 3);

        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 5; i++)
        {
            using var res = await client.SendAsync(Get("/v1/health"), _ct);
            codes.Add(res.StatusCode);
        }

        codes.Take(3).Should().AllBeEquivalentTo(HttpStatusCode.OK);
        codes.Skip(3).Should().AllBeEquivalentTo(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task ClientCertificateRequired_WhenThumbprintsConfigured()
    {
        var client = await StartAsync(o => o.Api.ClientCertificateThumbprints.Add(new string('A', 40)));

        using var res = await client.SendAsync(Get("/v1/health"), _ct);

        res.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Pulls_AreAudited_IncludingFailures()
    {
        var client = await StartAsync();
        await _store!.AppendAsync(BatchKinds.PerfCounters, Now, "{}", _ct);

        using (await client.SendAsync(Get("/v1/batches"), _ct))
        {
        }

        using (await client.SendAsync(Get("/v1/batches", "bad"), _ct))
        {
        }

        var stats = await _store.GetStatsAsync(_ct);
        stats.LastPullUtc.Should().NotBeNull();

        await using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_store.DatabasePath}");
        await conn.OpenAsync(_ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT status || ':' || items FROM pull_audit ORDER BY id;";
        var rows = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(_ct);
        while (await reader.ReadAsync(_ct))
        {
            rows.Add(reader.GetString(0));
        }

        rows.Should().Equal("200:1", "401:0");
    }

    [Fact]
    public void QueryParsing_Defaults()
    {
        AgentApi.TryParseQuery(new QueryCollection(), 500, 5000, out var since, out var kinds, out var limit, out _).Should().BeTrue();
        since.Should().Be(0);
        kinds.Should().BeNull();
        limit.Should().Be(500);
    }
}
