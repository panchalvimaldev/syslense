using System.Net;
using System.Text.Json;
using SysLense.Contracts;
using SysLense.Contracts.Api;
using SysLense.Contracts.Payloads;
using SysLense.Server.Cli;
using SysLense.Server.Configuration;
using SysLense.Server.Security;
using SysLense.Server.Tests.Support;

namespace SysLense.Server.Tests.Cli;

public class ServerCommandLineTests
{
    private static ServerCommand Parse(params string[] args)
    {
        ServerCommandLine.TryParse(args, out var cmd, out var error).Should().BeTrue(error);
        return cmd!;
    }

    private static string Fail(params string[] args)
    {
        ServerCommandLine.TryParse(args, out _, out var error).Should().BeFalse();
        return error;
    }

    [Fact]
    public void NoArguments_OrHostOptions_MeanRun()
    {
        Parse().Name.Should().Be("run");
        var run = Parse("--urls", "x");
        run.Name.Should().Be("run");
        run.PassThrough.Should().Equal("--urls", "x");
        Parse("run", "--environment", "Development").PassThrough.Should().Equal("--environment", "Development");
    }

    [Theory]
    [InlineData("help")]
    [InlineData("--help")]
    [InlineData("-h")]
    [InlineData("/?")]
    public void HelpForms(string arg) => Parse(arg).Name.Should().Be("help");

    [Fact]
    public void Status_TakesAnOptionalDataFolder()
    {
        Parse("status").Name.Should().Be("status");
        Parse("status", "--data-dir", @"D:\SysLense").Get("data-dir").Should().Be(@"D:\SysLense");
        ServerCommandLine.Usage.Should().Contain("status").And.NotContain("agent add");
    }

    [Theory]
    [InlineData("frobnicate")]
    [InlineData("agent", "add")]
    [InlineData("status", "--bogus", "x")]
    [InlineData("status", "--data-dir")]
    [InlineData("status", "stray")]
    public void Errors(params string[] args) => Fail(args).Should().NotBeNullOrWhiteSpace();
}

public sealed class ServerStatusCommandTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly StringWriter _out = new();
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _out.Dispose();
        _dir.Dispose();
    }

    private ServerCli.CliContext Context => new(_dir.Path, new FakeProtector(), _out);

    private ServerOptions Options()
    {
        var o = new ServerOptions();
        o.Agent.ConfigFile = _dir.File("agent.json");
        return o;
    }

    [Fact]
    public async Task WithoutAnAgent_ItSaysHowToInstallOne()
    {
        (await ServerCli.StatusAsync(Context, Options(), _ct)).Should().Be(1);

        _out.ToString().Should().Contain("Not ready").And.Contain("not installed").And.Contain("syslense-agent install");
    }

    [Fact]
    public async Task WithTheLocalAgent_ItShowsItsHealth_OrAReadableError()
    {
        File.WriteAllText(_dir.File("agent.json"), $$"""
            { "SysLense": { "Api": { "Port": 7450, "CertificateThumbprint": "{{new string('A', 40)}}",
              "LocalApiKeyProtected": "{{new FakeProtector().ProtectString("agent-key-0123456789")}}" } } }
            """);
        var health = new AgentHealth("0.0.1", ContractVersion.Current, "WEB01", "UTC", DateTime.UtcNow, DateTime.UtcNow,
            [new CollectorHealth("perf.counters", CollectorStatus.Ok, null, null, 0, null)],
            new StorageHealth(true, 1 << 20, 1L << 30, 14, 10, 1, 10, null, null), new AgentFootprint(0.2, 1, 1));
        var json = JsonSerializer.Serialize(health, ContractsJsonContext.Default.AgentHealth);

        (await ServerCli.StatusAsync(Context, Options(), _ct, _ => new StubHandler(HttpStatusCode.OK, json))).Should().Be(0);
        _out.ToString().Should().Contain("https://127.0.0.1:7450").And.Contain("API key found").And.Contain("OK: WEB01").And.Contain("perf.counters");

        (await ServerCli.StatusAsync(Context, Options(), _ct, _ => new StubHandler(HttpStatusCode.Unauthorized, ""))).Should().Be(1);
        _out.ToString().Should().Contain("Failed:").And.Contain("401");
    }

    private sealed class StubHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") });
    }
}
