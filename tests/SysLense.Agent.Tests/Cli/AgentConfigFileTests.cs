using SysLense.Agent.Cli;
using SysLense.Agent.Tests.Support;

namespace SysLense.Agent.Tests.Cli;

public class AgentConfigFileTests
{
    [Fact]
    public void Set_PreservesUnrelatedSettings_AndRoundTrips()
    {
        using var dir = new TempDirectory();
        var path = dir.File("agent.json");
        File.WriteAllText(path, """
            {
              // operator comment
              "SysLense": { "Storage": { "RetentionDays": 7 }, "Api": { "Port": 1 } },
              "Logging": { "LogLevel": { "Default": "Warning" } }
            }
            """);

        var root = AgentConfigFile.Load(path);
        AgentConfigFile.Set(root, "Api", "Port", 7444);
        AgentConfigFile.Set(root, "Api", "CertificateThumbprint", "ABC");
        AgentConfigFile.Save(path, root);

        var reloaded = AgentConfigFile.Load(path);
        AgentConfigFile.GetString(reloaded, "Api", "CertificateThumbprint").Should().Be("ABC");
        reloaded["SysLense"]!["Api"]!["Port"]!.GetValue<int>().Should().Be(7444);
        reloaded["SysLense"]!["Storage"]!["RetentionDays"]!.GetValue<int>().Should().Be(7);
        reloaded["Logging"]!["LogLevel"]!["Default"]!.GetValue<string>().Should().Be("Warning");
    }

    [Fact]
    public void Load_MissingFile_ReturnsEmpty()
    {
        using var dir = new TempDirectory();
        AgentConfigFile.Load(dir.File("missing.json")).Should().BeEmpty();
    }
}
