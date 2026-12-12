using System.Net;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SysLense.Agent;
using SysLense.Agent.Api;
using SysLense.Agent.Collectors;
using SysLense.Agent.Configuration;
using SysLense.Contracts.Api;
using SysLense.Server.Agents;
using SysLense.Server.Hosting;
using SysLense.Server.Security;
using SysLense.Server.Storage;
using SysLense.Server.Tests.Support;

namespace SysLense.Server.Tests.Trust;

/// <summary>
/// SPEC §11.3: during a full collection cycle nothing leaves the server. The real Agent (every collector reading this
/// machine, the pull API on loopback HTTPS) and the real App (puller, store, pages) run in this process while the
/// runtime's own network telemetry is recorded; every connect, DNS lookup and HTTP request must stay on this machine.
/// The health check joins this cycle when it exists (Phase H).
/// </summary>
public sealed class NoOutboundConnectionsTests : IAsyncDisposable
{
    private const string Key = "test-key-0123456789";
    private readonly TempDirectory _dir = new();
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private WebApplication? _agent;
    private WebApplication? _app;

    public async ValueTask DisposeAsync()
    {
        foreach (var host in new[] { _app, _agent })
        {
            if (host is not null)
            {
                await host.StopAsync();
                await host.DisposeAsync();
            }
        }

        _dir.Dispose();
    }

    [Fact]
    public async Task AFullCollectionAndPullCycle_ConnectsOnlyWithinThisMachine()
    {
        using var audit = new NetworkAudit();
        using var certificate = Certificate();
        var port = await StartAgentAsync(certificate);
        await StartAppAsync(port, certificate.Thumbprint);

        // Wait until every enabled collector has run once and the App has imported from the Agent over HTTPS.
        var collectors = _agent!.Services.GetRequiredService<CollectorHealthRegistry>();
        var store = _app!.Services.GetRequiredService<DuckDbStore>();
        var deadline = DateTime.UtcNow.AddSeconds(90);
        while (DateTime.UtcNow < deadline
               && (collectors.Snapshot().Any(c => c.Status == CollectorStatus.Starting)
                   || await store.GetAgentStateAsync(LocalAgent.Id, _ct) is not { BatchesIngested: > 0 }))
        {
            await Task.Delay(250, _ct);
        }

        collectors.Snapshot().Should().NotContain(c => c.Status == CollectorStatus.Starting, "every enabled collector ran");
        (await store.GetAgentStateAsync(LocalAgent.Id, _ct))!.BatchesIngested.Should().BePositive("the App pulled from the Agent");

        var client = _app.GetTestClient();
        foreach (var page in new[] { "/", "/health-check", "/settings" })
        {
            (await client.GetAsync(new Uri(page, UriKind.Relative), _ct)).StatusCode.Should().Be(HttpStatusCode.OK, page);
        }

        // SPEC §11.3: the health check, its export and the text for an AI assistant stay on this machine too.
        var report = await _app.Services.GetRequiredService<SysLense.Server.HealthCheck.HealthCheckRunner>()
            .RunAsync(DateTime.UtcNow.AddDays(-1), DateTime.UtcNow, "manual", _ct);
        SysLense.Core.HealthCheck.AiSummary.Build(report).Should().NotBeEmpty();
        (await client.GetAsync(new Uri($"/health-check/report/{report.Id}.html", UriKind.Relative), _ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        audit.Connects.Should().Contain(c => NetworkAudit.IsLocalSocketAddress(c, NetworkAudit.LocalAddresses()),
            "the App's pull over loopback must be seen, or the audit is not recording anything");
        audit.OutboundAttempts().Should().BeEmpty("SysLense makes no outbound network connections (AGENTS.md, SPEC §11.3); made by:\n{0}",
            string.Join("\n\n", audit.OutboundConnectStacks));
    }

    [Theory]
    [InlineData("InterNetwork:16:{31,144,127,0,0,1,0,0,0,0,0,0,0,0}", true)]
    [InlineData("InterNetwork:16:{1,187,198,51,100,7,0,0,0,0,0,0,0,0}", false)]
    [InlineData("InterNetworkV6:28:{31,144,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,1,0,0,0,0}", true)]
    [InlineData("InterNetworkV6:28:{1,187,0,0,0,0,32,1,13,184,0,0,0,0,0,0,0,0,0,0,0,1,0,0,0,0}", false)]
    [InlineData("Unix:110:{0,0}", true)]
    [InlineData("garbage", false)]
    public void TheAudit_TellsLocalFromOutboundAddresses(string socketAddress, bool local) =>
        NetworkAudit.IsLocalSocketAddress(socketAddress, NetworkAudit.LocalAddresses()).Should().Be(local);

    /// <summary>Re-imported from PKCS#12: SChannel cannot use the ephemeral key of a freshly created certificate.</summary>
    private static X509Certificate2 Certificate()
    {
        using var temp = UiCertificate.CreateSelfSigned();
        return X509CertificateLoader.LoadPkcs12(temp.Export(X509ContentType.Pkcs12, string.Empty), string.Empty);
    }

    /// <summary>The Agent as installed: every collector with its real Windows sources, the pull API on loopback HTTPS.</summary>
    private async Task<int> StartAgentAsync(X509Certificate2 certificate)
    {
        var options = new AgentOptions();
        options.Api.ApiKeySha256 = ApiKey.Hash(Key);
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = _dir.Path });
        builder.Services.AddSingleton(Options.Create(options));
        AgentHost.AddAgentServices(builder.Services, options, Path.Combine(_dir.Path, "agent"));
        builder.Services.AddAgentApi(options);
        builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l => l.UseHttps(certificate)));

        _agent = builder.Build();
        _agent.UseAgentApi();
        await _agent.StartAsync(_ct);
        var address = _agent.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return new Uri(address).Port;
    }

    /// <summary>The App as installed, pulling from that Agent every 10 s; its pages are rendered in memory.</summary>
    private async Task StartAppAsync(int agentPort, string thumbprint)
    {
        var dataDirectory = Path.Combine(_dir.Path, "app");
        TestData.WriteServerJson(dataDirectory, new SysLense.Server.Configuration.AgentConfig
        {
            Id = LocalAgent.Id,
            Url = $"https://127.0.0.1:{agentPort}",
            CertificateThumbprint = thumbprint,
            ApiKeyProtected = new DpapiSecretProtector().ProtectString(Key),
        });
        _app = ServerHost.Build([$"--SysLense:DataDirectory={dataDirectory}", "--SysLense:Agent:PullIntervalSeconds=10", "--SysLense:Ui:Authentication=None"],
            b => b.WebHost.UseTestServer());
        await _app.StartAsync(_ct);
    }
}
