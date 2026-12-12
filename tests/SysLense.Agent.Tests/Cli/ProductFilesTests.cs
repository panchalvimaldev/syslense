using System.Text.Json.Nodes;
using SysLense.Agent.Cli;
using SysLense.Agent.Tests.Support;

namespace SysLense.Agent.Tests.Cli;

/// <summary>The installer's file work, on temporary folders. The whole install is tested by packaging/test-install.ps1 in CI.</summary>
public sealed class ProductFilesTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void FindPackage_NeedsBothProgramsAndTheLauncher()
    {
        var zip = Package("1");

        ProductFiles.FindPackage(Path.Combine(zip, "Agent") + Path.DirectorySeparatorChar).Should().Be(zip);

        File.Delete(Path.Combine(zip, "App", "syslense-server.exe"));
        ProductFiles.FindPackage(Path.Combine(zip, "Agent")).Should().BeNull();
    }

    [Fact]
    public void Deploy_ReplacesTheOldVersion_IncludingFilesTheNewOneNoLongerHas()
    {
        var target = _dir.File("installed");
        ProductFiles.Deploy(Package("1", "old.dll"), target);

        ProductFiles.Deploy(Package("2", "new.dll"), target);

        File.ReadAllText(Path.Combine(target, "App", "syslense-server.exe")).Should().Be("2");
        File.Exists(Path.Combine(target, "App", "wwwroot", "new.dll")).Should().BeTrue();
        File.Exists(Path.Combine(target, "App", "wwwroot", "old.dll")).Should().BeFalse();
        Directory.EnumerateDirectories(target).Select(Path.GetFileName).Should().BeEquivalentTo("Agent", "App");
    }

    [Fact]
    public void Deploy_ThatFailsWhileCopying_LeavesTheInstalledVersion()
    {
        var target = _dir.File("installed");
        ProductFiles.Deploy(Package("1"), target);
        var broken = Package("2");
        Directory.Delete(Path.Combine(broken, "App"), recursive: true);

        var act = () => ProductFiles.Deploy(broken, target);

        act.Should().Throw<DirectoryNotFoundException>();
        File.ReadAllText(Path.Combine(target, "Agent", "syslense-agent.exe")).Should().Be("1");
        File.ReadAllText(Path.Combine(target, "App", "syslense-server.exe")).Should().Be("1");
    }

    [Fact]
    public void RemoveProgram_KeepsFilesThatAreNotOurs()
    {
        var target = _dir.File("installed");
        ProductFiles.Deploy(Package("1"), target);
        File.WriteAllText(Path.Combine(target, "my-notes.txt"), "mine");

        ProductFiles.RemoveProgram(target);

        Directory.EnumerateFileSystemEntries(target).Select(Path.GetFileName).Should().Equal("my-notes.txt");

        File.Delete(Path.Combine(target, "my-notes.txt"));
        ProductFiles.RemoveProgram(target);
        Directory.Exists(target).Should().BeFalse();
    }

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
    public void Uninstall_WithoutAYes_ChangesNothing()
    {
        CommandLine.TryParse(["uninstall-all"], out var cmd, out _).Should().BeTrue();
        using var output = new StringWriter();

        ProductSetup.Uninstall(cmd!, new StringReader("no"), output).Should().Be(1);

        output.ToString().Should().Contain("Nothing was changed.");
    }

    private string Package(string version, string extra = "a.dll")
    {
        var root = _dir.File("zip-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "Agent"));
        Directory.CreateDirectory(Path.Combine(root, "App", "wwwroot"));
        File.WriteAllText(Path.Combine(root, "Agent", "syslense-agent.exe"), version);
        File.WriteAllText(Path.Combine(root, "App", "syslense-server.exe"), version);
        File.WriteAllText(Path.Combine(root, "App", "wwwroot", extra), version);
        File.WriteAllText(Path.Combine(root, "syslense.cmd"), version);
        File.WriteAllText(Path.Combine(root, "LICENSE"), version);
        return root;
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
