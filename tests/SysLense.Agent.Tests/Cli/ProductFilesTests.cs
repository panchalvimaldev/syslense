using System.Text.Json.Nodes;
using SysLense.Agent.Cli;
using SysLense.Agent.Tests.Support;

namespace SysLense.Agent.Tests.Cli;

/// <summary>The uninstaller's file work, on temporary folders. The whole Setup is tested by packaging/test-setup.ps1 in CI.</summary>
public sealed class ProductFilesTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void RemoveData_DeletesTheMachineFolder_ButOnlyOurFilesElsewhere()
    {
        var machine = Folder("machine", "agent.json", "agent.db");
        var shared = Folder("shared", "agent.db", "agent.db-wal", "payroll.xlsx");
        var own = Folder("own", "syslense.duckdb", "server.json");

        var done = ProductFiles.RemoveData(machine, shared, own);

        done.Should().BeEquivalentTo(machine, shared, own);
        Directory.Exists(machine).Should().BeFalse();
        Directory.Exists(own).Should().BeFalse();
        Directory.EnumerateFiles(shared).Select(Path.GetFileName).Should().Equal("payroll.xlsx");
    }

    [Fact]
    public void ConfiguredDataDirectory_ResolvesRelativePaths_AndIsNullWhenNotSet()
    {
        var file = _dir.File("agent.json");
        ProductFiles.ConfiguredDataDirectory(file, _dir.Path).Should().BeNull();
        File.WriteAllText(file, """{ "SysLense": { "DataDirectory": "" } }""");
        ProductFiles.ConfiguredDataDirectory(file, _dir.Path).Should().BeNull();
        File.WriteAllText(file, """{ "SysLense": { "DataDirectory": "data" } } // comment""");
        ProductFiles.ConfiguredDataDirectory(file, _dir.Path).Should().Be(_dir.File("data"));
    }

    [Theory]
    [InlineData(@"C:\Program Files\SysLense\Agent\", true)]
    [InlineData(@"c:\program files\syslense", true)]
    [InlineData(@"C:\Program Files\SysLenseOther", false)]
    [InlineData(@"C:\Temp", false)]
    public void IsInside_ComparesWholeFolderNames(string path, bool inside) =>
        ProductFiles.IsInside(path, @"C:\Program Files\SysLense").Should().Be(inside);

    [Theory]
    [InlineData("""{}""", null, true, 7444)]
    [InlineData("""{ "SysLense": { "Api": { "Port": 7555 } } }""", null, true, 7555)]
    [InlineData("""{ "SysLense": { "Api": { "Port": 7555 } } }""", "7666", true, 7666)]
    [InlineData("""{}""", "0", false, 0)]
    [InlineData("""{}""", "x", false, 0)]
    public void Port_IsTheOption_ElseTheConfiguredOne_ElseTheDefault(string config, string? option, bool ok, int expected)
    {
        CommandLine.TryParse(option is null ? ["install-all"] : ["install-all", "--port", option], out var cmd, out _).Should().BeTrue();

        AgentCli.TryGetPort(cmd!, JsonNode.Parse(config)!.AsObject(), TextWriter.Null, out var port).Should().Be(ok);

        port.Should().Be(expected);
    }

    [Fact]
    public void AppPort_TakesTheNextFreePort_AndKeepsTheConfiguredOne()
    {
        var file = _dir.File("server.json");

        ProductSetup.AppPort(file, new HashSet<int> { 80 }).Should().Be(7443);
        File.Exists(file).Should().BeFalse("the default needs no setting");

        File.WriteAllText(file, """{ "SysLense": { "Retention": { "Days": 30 } } }""");
        ProductSetup.AppPort(file, new HashSet<int> { 7443, 7444 }).Should().Be(7445);
        File.ReadAllText(file).Should().Contain("7445").And.Contain("30");

        ProductSetup.AppPort(file, new HashSet<int> { 7445 }).Should().Be(7445, "an update keeps the port");
    }

    [Fact]
    public void Uninstall_WithoutAYes_ChangesNothing()
    {
        CommandLine.TryParse(["uninstall-all"], out var cmd, out _).Should().BeTrue();
        using var output = new StringWriter();

        ProductSetup.Uninstall(cmd!, new StringReader("no"), output).Should().Be(1);

        output.ToString().Should().Contain("Nothing was changed.");
    }

    private string Folder(string name, params string[] files)
    {
        var path = _dir.File(name);
        Directory.CreateDirectory(path);
        foreach (var file in files)
        {
            File.WriteAllText(Path.Combine(path, file), "x");
        }

        return path;
    }
}
