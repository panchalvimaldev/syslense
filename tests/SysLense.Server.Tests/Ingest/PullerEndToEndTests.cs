using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using SysLense.Agent.Api;
using SysLense.Agent.Collectors;
using SysLense.Agent.Configuration;
using SysLense.Agent.Storage;
using SysLense.Contracts;
using SysLense.Contracts.Payloads;
using SysLense.Server.Agents;
using SysLense.Server.Cli;
using SysLense.Server.Configuration;
using SysLense.Server.Ingest;
using SysLense.Server.Storage;
using SysLense.Server.Tests.Support;
using static SysLense.Server.Tests.Support.TestData;

namespace SysLense.Server.Tests.Ingest;

/// <summary>The Server's puller against the real Agent API (in-memory TestServer), store and contracts.</summary>
public sealed class PullerEndToEndTests : IAsyncDisposable
{
    private const string Key = "test-key-0123456789";
    private static readonly DateTime T0 = new(2025, 11, 25, 10, 0, 0, DateTimeKind.Utc);
    private readonly TempDirectory _dir = new();
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly FakeProtector _protector = new();
    private readonly DuckDbStore _store;
    private readonly List<IAsyncDisposable> _agents = [];
    private WebApplication? _agentApp;
    private GzipDecompressingHandler? _lastHandler;

    public PullerEndToEndTests() => _store = Store(_dir);

    public async ValueTask DisposeAsync()
    {
        foreach (var a in _agents)
        {
            await a.DisposeAsync();
        }

        _store.Dispose();
        _dir.Dispose();
    }

    private sealed class AgentInstance(WebApplication app, SqliteBatchStore store) : IAsyncDisposable
    {
        public SqliteBatchStore Store => store;

        public async ValueTask DisposeAsync()
        {
            await app.StopAsync();
            await app.DisposeAsync();
            store.Dispose();
        }
    }

    /// <summary>Starts an agent API over a fresh SQLite buffer (a new file = a "reinstalled" agent).</summary>
    private async Task<SqliteBatchStore> StartAgentAsync(TimeSpan? retention = null)
    {
        var options = new AgentOptions();
        options.Api.ApiKeySha256 = ApiKey.Hash(Key);
        // Own empty content root: the test folder holds both the Server's and the Agent's appsettings.json.
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = _dir.Path });
        builder.WebHost.UseTestServer();
        builder.Services.AddOptions<AgentOptions>().Configure(o => o.Api.ApiKeySha256 = ApiKey.Hash(Key));
        var store = new SqliteBatchStore(_dir.File($"agent-{Guid.NewGuid():N}.db"), retention ?? TimeSpan.FromDays(14), 1L << 30);
        builder.Services.AddSingleton<IBatchStore>(store);
        builder.Services.AddSingleton<StorageHealthState>();
        builder.Services.AddSingleton<CollectorHealthRegistry>();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddAgentApi(options);

        var app = builder.Build();
        app.UseAgentApi();
        await app.StartAsync(_ct);
        _agentApp = app;
        _agents.Add(new AgentInstance(app, store));
        return store;
    }

    private AgentPuller Puller(Action<ServerOptions>? configure = null)
    {
        var options = Options(configure);
        var clients = new AgentClientFactory(_protector, options, _ =>
        {
            _lastHandler = new GzipDecompressingHandler(_agentApp!.GetTestServer().CreateHandler());
            return _lastHandler;
        });
        return new AgentPuller(clients, _store, options, Clock(), Log<AgentPuller>());
    }

    private static Task<long> AppendCpu(SqliteBatchStore agent, int minute, double value, DateTime? created = null) =>
        agent.AppendAsync(BatchKinds.PerfCounters, created ?? DateTime.UtcNow,
            new MetricsPayload([Point(MetricNames.CpuTotalPct, null, T0.AddMinutes(minute), value)]),
            ContractsJsonContext.Default.MetricsPayload, CancellationToken.None);

    [Fact]
    public async Task Pull_IngestsEverything_RecordsHealth_AndUsesGzip()
    {
        var agentStore = await StartAgentAsync();
        for (var i = 0; i < 3; i++)
        {
            await AppendCpu(agentStore, i, 10 * (i + 1));
        }

        var agent = NewAgent(key: Key, protector: _protector);
        var result = await Puller().PullOnceAsync(agent, _ct);

        result.Should().Be(new PullResult(true, 3, false, null));
        var state = await _store.GetAgentStateAsync(agent.Id, _ct);
        state!.Cursor.Should().Be(3);
        state.LastSuccessUtc.Should().Be(Now);
        state.AgentVersion.Should().NotBeNullOrEmpty();
        state.HealthJson.Should().Contain("collectors");
        (await _store.CountAsync("metrics", agent.Id, _ct)).Should().Be(3);
        _lastHandler!.CompressedResponses.Should().BeGreaterThan(0);

        var again = await Puller().PullOnceAsync(agent, _ct);
        again.Batches.Should().Be(0, "nothing new since the cursor");
    }

    [Fact]
    public async Task Pull_PagesWithBackPressure_AndReportsMorePending()
    {
        var agentStore = await StartAgentAsync();
        for (var i = 0; i < 5; i++)
        {
            await AppendCpu(agentStore, i, i);
        }

        var agent = NewAgent(key: Key, protector: _protector);
        var puller = Puller(o =>
        {
            o.Ingest.PageSize = 2;
            o.Ingest.MaxPagesPerCycle = 2;
        });

        var first = await puller.PullOnceAsync(agent, _ct);
        first.Should().Be(new PullResult(true, 4, true, null));

        var second = await puller.PullOnceAsync(agent, _ct);
        second.Should().Be(new PullResult(true, 1, false, null));
        (await _store.GetAgentStateAsync(agent.Id, _ct))!.Cursor.Should().Be(5);
    }

    [Fact]
    public async Task Pull_DetectsBatchesPrunedOnTheAgent_AsAGap()
    {
        var agentStore = await StartAgentAsync(retention: TimeSpan.FromDays(1));
        var agent = NewAgent(key: Key, protector: _protector);
        // The agent prunes oldest-first, so batches 1-3 (all expired) go together; 1 was pulled, 2-3 never were.
        var old = DateTime.UtcNow.AddDays(-3);
        await AppendCpu(agentStore, 0, 1, old);
        (await Puller().PullOnceAsync(agent, _ct)).Success.Should().BeTrue();

        await AppendCpu(agentStore, 1, 1, old);
        await AppendCpu(agentStore, 2, 1, old);
        await AppendCpu(agentStore, 3, 1);
        await agentStore.PruneAsync(DateTime.UtcNow, _ct);

        var result = await Puller().PullOnceAsync(agent, _ct);

        result.Batches.Should().Be(1);
        var gap = (await _store.GetRecentEventsAsync(agent.Id, 10, _ct)).Should().ContainSingle(e => e.Kind == IngestEventKinds.Gap).Subject;
        gap.Detail.Should().Contain("2..3");
        (await _store.GetAgentStateAsync(agent.Id, _ct))!.Cursor.Should().Be(4);
    }

    [Fact]
    public async Task Pull_DetectsARecreatedAgentBuffer_AndStartsOver()
    {
        var first = await StartAgentAsync();
        for (var i = 0; i < 5; i++)
        {
            await AppendCpu(first, i, 1);
        }

        var agent = NewAgent(key: Key, protector: _protector);
        (await Puller().PullOnceAsync(agent, _ct)).Batches.Should().Be(5);

        // Reinstalled agent: a new buffer whose cursors start again at 1.
        var second = await StartAgentAsync();
        await AppendCpu(second, 10, 2);
        await AppendCpu(second, 11, 2);

        var result = await Puller().PullOnceAsync(agent, _ct);

        result.Batches.Should().Be(2);
        (await _store.GetAgentStateAsync(agent.Id, _ct))!.Cursor.Should().Be(2);
        (await _store.GetRecentEventsAsync(agent.Id, 10, _ct)).Should().Contain(e => e.Kind == IngestEventKinds.AgentReset);
        (await _store.CountAsync("metrics", agent.Id, _ct)).Should().Be(7);
    }

    [Fact]
    public async Task Pull_WithAWrongKey_FailsWithAHint_AndRecordsTheError()
    {
        await StartAgentAsync();
        var agent = NewAgent(key: "wrong-key-0123456789", protector: _protector);

        var result = await Puller().PullOnceAsync(agent, _ct);

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("401");
        var state = await _store.GetAgentStateAsync(agent.Id, _ct);
        state!.LastError.Should().Be(result.Error);
        state.ConsecutiveFailures.Should().Be(1);
    }

    [Fact]
    public async Task Pull_WhenTheAgentIsUnreachable_RecordsAReadableError()
    {
        var agent = NewAgent(key: Key, protector: _protector);
        var options = Options();
        var clients = new AgentClientFactory(_protector, options, _ => new ThrowingHandler());
        var puller = new AgentPuller(clients, _store, options, Clock(), Log<AgentPuller>());

        var result = await puller.PullOnceAsync(agent, _ct);

        result.Success.Should().BeFalse();
        result.Error.Should().NotBeNullOrWhiteSpace();
        (await _store.GetAgentStateAsync(agent.Id, _ct))!.LastError.Should().Be(result.Error);
    }

    [Fact]
    public async Task Scheduler_ImportsFromTheLocalAgent_OnlyWhileItIsSetUpAndEnabled()
    {
        await StartAgentAsync();
        var options = Options();
        options.CurrentValue.Agent.ConfigFile = _dir.File("no-agent.json");
        var clients = new AgentClientFactory(_protector, options, _ => new GzipDecompressingHandler(_agentApp!.GetTestServer().CreateHandler()));
        var puller = new AgentPuller(clients, _store, options, TimeProvider.System, Log<AgentPuller>());
        using var scheduler = new PullScheduler(puller, options, TimeProvider.System, Log<PullScheduler>());
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_ct);

        scheduler.Reconcile(cts.Token);
        scheduler.RunningAgentIds.Should().BeEmpty("no Agent is installed yet");

        var agent = NewAgent(Key, _protector);
        options.CurrentValue.Agent.Url = agent.Url;
        options.CurrentValue.Agent.CertificateThumbprint = agent.CertificateThumbprint;
        options.CurrentValue.Agent.ApiKeyProtected = agent.ApiKeyProtected;
        scheduler.Reconcile(cts.Token);
        scheduler.RunningAgentIds.Should().Equal(LocalAgent.Id);

        options.CurrentValue.Agent.Enabled = false;
        scheduler.Reconcile(cts.Token);
        scheduler.RunningAgentIds.Should().BeEmpty();

        await cts.CancelAsync();
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("No connection could be made because the target machine actively refused it.",
                new System.Net.Sockets.SocketException(10061));
    }
}
