using System.Text.Json.Nodes;
using SysLense.Agent.Api;
using SysLense.Agent.Cli;
using SysLense.Server.Agents;
using SysLense.Server.Configuration;
using SysLense.Server.Security;
using SysLense.Server.Tests.Support;

namespace SysLense.Server.Tests.Ingest;

/// <summary>How the App finds the Agent on the same server (SPEC §2).</summary>
public sealed class LocalAgentTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    private LocalAgentOptions Options() => new() { ConfigFile = _dir.File("agent.json") };

    private void WriteAgentJson(string api) => File.WriteAllText(_dir.File("agent.json"), $$"""{ "SysLense": { "Api": {{{api}}} } }""");

    [Fact]
    public void NoAgent_IsReported_WithHowToInstall()
    {
        var status = LocalAgent.Resolve(Options());

        status.CanPull.Should().BeFalse();
        status.Problem.Should().Contain("not installed").And.Contain("syslense-agent install");
        status.Agent.Id.Should().Be(LocalAgent.Id);
        status.Agent.Name.Should().Be(Environment.MachineName);
    }

    [Fact]
    public void InstalledAgent_IsReadFromItsConfig()
    {
        WriteAgentJson($$""" "Port": 7450, "CertificateThumbprint": "ab:{{new string('c', 38)}}", "LocalApiKeyProtected": "AQID" """);

        var status = LocalAgent.Resolve(Options());

        status.Problem.Should().BeNull();
        status.CanPull.Should().BeTrue();
        status.Agent.Url.Should().Be("https://127.0.0.1:7450");
        status.Agent.CertificateThumbprint.Should().Be("AB" + new string('C', 38));
        status.Agent.ApiKeyProtected.Should().Be("AQID");
    }

    [Fact]
    public void HalfInstalledOrDisabledAgents_AreExplained()
    {
        WriteAgentJson(""" "Port": 7444 """);
        LocalAgent.Resolve(Options()).Problem.Should().Contain("not fully set up");

        WriteAgentJson($$""" "Enabled": false, "CertificateThumbprint": "{{new string('A', 40)}}" """);
        LocalAgent.Resolve(Options()).Problem.Should().Contain("API is disabled");

        File.WriteAllText(_dir.File("agent.json"), "{ not json");
        LocalAgent.Resolve(Options()).Problem.Should().Contain("Cannot read");
    }

    [Fact]
    public void Settings_OverrideTheAgentConfig_AndCanStopImporting()
    {
        WriteAgentJson($$""" "Port": 7450, "CertificateThumbprint": "{{new string('A', 40)}}", "LocalApiKeyProtected": "AQID" """);
        var options = Options();
        options.Url = "https://127.0.0.1:9000";
        options.Enabled = false;
        options.PullIntervalSeconds = 30;

        var status = LocalAgent.Resolve(options);

        status.Problem.Should().BeNull();
        status.CanPull.Should().BeFalse("importing is switched off");
        status.Agent.Url.Should().Be("https://127.0.0.1:9000");
        status.Agent.PullIntervalSeconds.Should().Be(30);
    }

    [Fact]
    public void TheKeyTheAgentStores_IsTheKeyTheAppSends()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // What 'syslense-agent install' and 'api-key' write.
        var root = new JsonObject();
        AgentCli.SetNewKey(root);
        root["SysLense"]!["Api"]!["CertificateThumbprint"] = new string('A', 40);
        File.WriteAllText(_dir.File("agent.json"), root.ToJsonString());

        var status = LocalAgent.Resolve(Options());
        var key = new DpapiSecretProtector().UnprotectString(status.Agent.ApiKeyProtected);

        status.Problem.Should().BeNull();
        ApiKey.Verify(key, root["SysLense"]!["Api"]!["ApiKeySha256"]!.GetValue<string>()).Should().BeTrue();
    }
}
