using System.Text.Json.Nodes;
using SysLense.Agent.Cli;
using SysLense.Agent.Configuration;
using SysLense.Agent.Tests.AppLogs;
using SysLense.Contracts.Payloads;
using SysLense.Core.Logs;
using SysLense.Core.Text;

namespace SysLense.Agent.Tests.Cli;

public sealed class AppLogCliTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("syslense-applog-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static AgentOptions Options(Action<AppLogSourceOptions>? configure = null)
    {
        var o = new AgentOptions();
        var source = AppLogFixtures.ExampleArchiver();
        configure?.Invoke(source);
        o.Collectors.AppLogs.Sources.Add(source);
        return o;
    }

    private static ParsedCommand Command(string verb, params string[] args)
    {
        CommandLine.TryParse([verb, .. args], out var cmd, out var error).Should().BeTrue(error);
        return cmd!;
    }

    [Fact]
    public void ApplogCommands_ParseTheirOptions()
    {
        var cmd = Command("applog-test", "--source", "ExampleArchiver", "--file", @"D:\Logs\a.log", "--show", "5");

        cmd.Get("source").Should().Be("ExampleArchiver");
        cmd.Get("file").Should().Be(@"D:\Logs\a.log");
        cmd.Get("show").Should().Be("5");
        Command("applog-add", "--file", "s.json").Get("file").Should().Be("s.json");
        Command("applog-remove", "--name", "X").Get("name").Should().Be("X");
        CommandLine.Usage.Should().Contain("applog-test").And.Contain("applog-add").And.Contain("applog-remove");
    }

    [Fact]
    public void ExampleConfig_ExtractsJobsFromTheArchiverFixture()
    {
        var source = AppLogFixtures.ExampleArchiver();
        var format = AppLogFormat.Create(source);
        var (entries, rejected) = format.ParseLines(File.ReadAllLines(AppLogFixtures.Path("archiver", "ExampleArchiver-20251125.log")),
            "ExampleArchiver-20251125.log", TextRedactor.Default, 200, 4000);

        rejected.Should().Be(0);
        entries.Should().HaveCount(22);
        entries[2].Event.Should().Be("backup:start");
        entries[2].Attributes.Should().Contain("backup_type", "full").And.Contain("thread", "Worker-1").And.Contain("job", "TenantC");
        entries[5].Event.Should().Be("compress_completed");
        entries[5].SizeBytes.Should().Be((long)Math.Round(9.8 * 1024 * 1024 * 1024));
        entries[^1].Level.Should().Be(AppLogLevels.Error, "the Failed pattern raises an INFO line to Error");
        entries[^2].Message.Should().Contain("https://***@offsite.example.net").And.Contain("Password=***;").And.NotContain("Fixture");

        var runs = AppLogJobs.Runs(entries);

        runs.Select(r => (r.Job, r.Instance, r.Outcome)).Should().Equal(
            ("backup", "TenantA", AppLogJobs.FailedOutcome),
            ("upload", "TenantB_DIFF_20251125_1200.7z", AppLogJobs.Succeeded),
            ("upload", "TenantB_DIFF_20251125_1200.7z", AppLogJobs.FailedOutcome),
            ("backup", "TenantB", AppLogJobs.Succeeded),
            ("backup", "TenantC", AppLogJobs.Succeeded),
            ("upload", "TenantC_FULL_20251125_0400.7z", AppLogJobs.Succeeded),
            ("backup", "TenantC", AppLogJobs.Succeeded));
        runs[0].StartUtc.Should().BeNull("the failure has no start and no logged duration");
        runs[1].StartUtc.Should().Be(new DateTime(2025, 11, 25, 12, 3, 0, DateTimeKind.Utc), "end − logged duration (the retry)");
        runs[2].DurationMs.Should().Be(18_000);
        runs[2].SizeBytes.Should().Be(12L * 1024 * 1024);
        runs[5].DurationMs.Should().Be(11_663_000);
        runs[6].DurationMs.Should().Be(2_831_000);
        runs[6].SizeBytes.Should().Be((long)Math.Round(41.3 * 1024 * 1024 * 1024));
    }

    [Fact]
    public void ApplogTest_SummarisesTheNewestFile_WithJobsAndSecretsMasked()
    {
        using var output = new StringWriter();

        var code = AppLogCli.Test(Command("applog-test", "--source", "examplearchiver", "--show", "50"), Options(), output);

        code.Should().Be(0);
        var text = output.ToString();
        text.Should().Contain("entries: 22").And.Contain("event backup:end: 3").And.Contain("job backup (TenantC)")
            .And.Contain("entity=TenantC").And.Contain("https://***@offsite.example.net").And.NotContain("Fixture");
    }

    [Fact]
    public void ApplogTest_ExplainsWhatIsWrong()
    {
        using var output = new StringWriter();

        AppLogCli.Test(Command("applog-test", "--source", "Missing"), Options(), output).Should().Be(2);
        AppLogCli.Test(Command("applog-test", "--source", "ExampleArchiver"), Options(s => s.Preset = "Nope"), output).Should().Be(2);
        AppLogCli.Test(Command("applog-test", "--source", "ExampleArchiver", "--file", AppLogFixtures.Path("none.log")), Options(), output).Should().Be(2);
        AppLogCli.Test(Command("applog-test", "--source", "ExampleArchiver"), Options(s => s.FilePattern = "*.nothing"), output).Should().Be(2);

        output.ToString().Should().Contain("Unknown source 'Missing'. Configured: ExampleArchiver.")
            .And.Contain("is invalid").And.Contain("File not found").And.Contain("No file matching *.nothing");
    }

    [Fact]
    public void ApplogTest_FailsWhenNothingParses()
    {
        using var output = new StringWriter();

        AppLogCli.Test(Command("applog-test", "--source", "ExampleArchiver", "--file", AppLogFixtures.Path("clef", "app-20251125.clef")), Options(), output)
            .Should().Be(1);
    }

    [Fact]
    public void ApplogAdd_AddsThenReplacesBySourceName_AndKeepsOtherSettings()
    {
        var config = Path.Combine(_dir, "agent.json");
        File.WriteAllText(config, """{ "SysLense": { "ServerUrl": "https://192.0.2.1:5443", "Collectors": { "AppLogs": { "Sources": [ { "Name": "Other", "Folder": "C:\\o", "Preset": "Generic" } ] } } } }""");
        using var output = new StringWriter();

        AppLogCli.Add(Command("applog-add", "--file", AppLogFixtures.ExamplePath("example-archiver.json")), config, TextReader.Null, output).Should().Be(0);
        AppLogCli.Add(Command("applog-add"), config, new StringReader("""{ "Name": "examplearchiver", "Folder": "D:\\Logs", "Preset": "Serilog" }"""), output)
            .Should().Be(0);

        output.ToString().Should().Contain("Added log source 'ExampleArchiver'").And.Contain("Updated log source 'examplearchiver'");
        var root = JsonNode.Parse(File.ReadAllText(config))!;
        root["SysLense"]!["ServerUrl"]!.GetValue<string>().Should().Be("https://192.0.2.1:5443");
        var sources = root["SysLense"]!["Collectors"]!["AppLogs"]!["Sources"]!.AsArray();
        sources.Select(s => s!["Name"]!.GetValue<string>()).Should().Equal("Other", "examplearchiver");
        sources[1]!["Preset"]!.GetValue<string>().Should().Be("Serilog");
    }

    [Fact]
    public void ApplogAdd_RejectsInvalidDefinitions_WithoutTouchingTheFile()
    {
        var config = Path.Combine(_dir, "agent.json");
        using var output = new StringWriter();

        AppLogCli.Add(Command("applog-add"), config, new StringReader("not json"), output).Should().Be(2);
        AppLogCli.Add(Command("applog-add"), config, new StringReader("[1]"), output).Should().Be(2);
        AppLogCli.Add(Command("applog-add"), config,
            new StringReader("""{ "Name": "Bad", "Folder": "C:\\l", "Preset": "Generic", "Jobs": [ { "Name": "bad name", "Start": "x" } ] }"""), output).Should().Be(2);

        output.ToString().Should().Contain("not valid JSON").And.Contain("not a valid job name");
        File.Exists(config).Should().BeFalse();
    }

    [Fact]
    public void ApplogRemove_RemovesByName()
    {
        var config = Path.Combine(_dir, "agent.json");
        using var output = new StringWriter();
        AppLogCli.Add(Command("applog-add", "--file", AppLogFixtures.ExamplePath("example-archiver.json")), config, TextReader.Null, output).Should().Be(0);

        AppLogCli.Remove(Command("applog-remove", "--name", "examplearchiver"), config, output).Should().Be(0);
        AppLogCli.Remove(Command("applog-remove", "--name", "examplearchiver"), config, output).Should().Be(1);
        AppLogCli.Remove(Command("applog-remove"), config, output).Should().Be(2);

        JsonNode.Parse(File.ReadAllText(config))!["SysLense"]!["Collectors"]!["AppLogs"]!["Sources"]!.AsArray().Should().BeEmpty();
        output.ToString().Should().Contain("Removed log source 'examplearchiver'").And.Contain("No configured log source named");
    }

    [Fact]
    public void WizardJson_BindsBackToTheSameDefinition()
    {
        var source = AppLogFixtures.ExampleArchiver();
        source.MinLevel = "Error";
        source.Multiline = false;
        source.Fields["entity"] = "db";
        source.Redact.Add("secret-[0-9]+");

        var bound = AppLogCli.Bind((JsonObject)JsonNode.Parse(LogSourceWizard.ToJson(source))!);

        bound.Should().BeEquivalentTo(source, "the wizard writes every definition setting");
        AppLogFormat.Validate(bound).Should().BeNull();
    }
}
