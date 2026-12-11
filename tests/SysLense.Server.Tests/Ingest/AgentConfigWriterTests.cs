using System.Text.Json.Nodes;
using SysLense.Core.Logs;
using SysLense.Server.Agents;
using SysLense.Server.Tests.Support;

namespace SysLense.Server.Tests.Ingest;

/// <summary>The App's Settings page saving custom log sources into the Agent's agent.json (D-086).</summary>
public sealed class AgentConfigWriterTests : IDisposable
{
    private const string Thumbprint = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    private string ConfigPath => Path.Combine(_dir.Path, "agent.json");

    /// <summary>What 'syslense-agent install' writes, plus one SQL instance; the ACL is tested separately.</summary>
    private AgentConfigWriter Installed(string? sources = null)
    {
        File.WriteAllText(ConfigPath, $$"""
            {
              // comments are allowed in agent.json
              "SysLense": {
                "Api": { "Port": 7450, "CertificateThumbprint": "{{Thumbprint}}", "LocalApiKeyProtected": "AQID" },
                "Collectors": { "Sql": { "Instances": [ { "Name": "SQLEXPRESS" } ] }{{(sources is null ? "" : $$""", "AppLogs": { "Sources": {{sources}} }""")}} }
              }
            }
            """);
        return new AgentConfigWriter(ConfigPath, secure: false);
    }

    private static AppLogSourceOptions Source(string name, string folder = @"D:\Logs\App") =>
        new() { Name = name, Folder = folder, FilePattern = "*.log", Format = "jsonl" };

    private JsonObject Root => JsonNode.Parse(File.ReadAllText(ConfigPath))!.AsObject();

    [Fact]
    public void Save_AddsTheSource_AndKeepsEveryOtherSetting()
    {
        var writer = Installed();

        writer.Save(Source("Orders")).Should().Be(ConfigChangeResult.Ok);

        var (sources, error) = writer.ReadSources();
        error.Should().BeNull();
        sources.Should().ContainSingle().Which.Should().BeEquivalentTo(Source("Orders"), o => o.Including(s => s.Name).Including(s => s.Folder).Including(s => s.Format));
        var root = Root["SysLense"]!;
        root["Api"]!["CertificateThumbprint"]!.GetValue<string>().Should().Be(Thumbprint);
        root["Api"]!["LocalApiKeyProtected"]!.GetValue<string>().Should().Be("AQID");
        root["Collectors"]!["Sql"]!["Instances"]![0]!["Name"]!.GetValue<string>().Should().Be("SQLEXPRESS");
        File.Exists(ConfigPath + ".tmp").Should().BeFalse("the file is replaced in one step");
    }

    [Fact]
    public void Save_ReplacesASourceWithTheSameName_IgnoringCase()
    {
        var writer = Installed("""[ { "Name": "Orders", "Folder": "C:\\Old", "Format": "jsonl" }, { "Name": "Web", "Folder": "C:\\Web", "Format": "jsonl" } ]""");

        writer.Save(Source("orders", @"D:\New")).Saved.Should().BeTrue();

        writer.ReadSources().Sources.Select(s => (s.Name, s.Folder)).Should().BeEquivalentTo([("Web", @"C:\Web"), ("orders", @"D:\New")]);
    }

    [Fact]
    public void Save_RefusesAnInvalidSource_AndWritesNothing()
    {
        var writer = Installed();
        var before = File.ReadAllText(ConfigPath);

        var result = writer.Save(new AppLogSourceOptions { Name = "Bad", Folder = "", FilePattern = @"logs\*.log", Format = "jsonl" });

        result.Saved.Should().BeFalse();
        result.Errors.Should().HaveCount(2).And.Contain(e => e.Contains("Folder is required")).And.Contain(e => e.Contains("no folders"));
        File.ReadAllText(ConfigPath).Should().Be(before);
    }

    [Fact]
    public void Remove_DeletesTheNamedSource_OrSaysThereIsNone()
    {
        var writer = Installed("""[ { "Name": "Orders", "Folder": "C:\\Logs", "Format": "jsonl" } ]""");

        writer.Remove("Missing").Errors.Should().ContainSingle().Which.Should().Contain("no log source named 'Missing'");
        writer.Remove("ORDERS").Should().Be(ConfigChangeResult.Ok);

        writer.ReadSources().Sources.Should().BeEmpty();
    }

    [Fact]
    public void WithoutTheAgent_NothingIsWritten_AndTheReasonSaysHowToInstall()
    {
        var writer = new AgentConfigWriter(ConfigPath, secure: false);

        writer.ReadSources().Error.Should().Contain("not installed").And.Contain("syslense-agent install");
        writer.Save(Source("Orders")).Errors.Should().ContainSingle().Which.Should().Contain("not installed");
        File.Exists(ConfigPath).Should().BeFalse();
    }

    [Fact]
    public void ACorruptFile_IsReported_NotOverwritten()
    {
        File.WriteAllText(ConfigPath, "{ not json");
        var writer = new AgentConfigWriter(ConfigPath, secure: false);

        writer.Save(Source("Orders")).Errors.Should().ContainSingle().Which.Should().StartWith("Could not update");
        File.ReadAllText(ConfigPath).Should().Be("{ not json");
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void TheProtectedAcl_AllowsOnlyAdministratorsAndSystem_WithNothingInherited()
    {
        var security = AgentConfigWriter.ProtectedFileSecurity();

        security.AreAccessRulesProtected.Should().BeTrue();
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(System.Security.Principal.SecurityIdentifier))
            .Cast<System.Security.AccessControl.FileSystemAccessRule>().ToList();
        rules.Select(r => ((System.Security.Principal.SecurityIdentifier)r.IdentityReference).Value)
            .Should().BeEquivalentTo(["S-1-5-32-544", "S-1-5-18"], "BUILTIN\\Administrators and SYSTEM");
        rules.Should().OnlyContain(r => r.AccessControlType == System.Security.AccessControl.AccessControlType.Allow
            && r.FileSystemRights == System.Security.AccessControl.FileSystemRights.FullControl);
    }
}
