using System.Text.Json.Nodes;
using SysLense.Agent.Cli;
using SysLense.Core.Logs;

namespace SysLense.Agent.Tests.AppLogs;

/// <summary>Shared custom log fixtures (tests/fixtures/customlogs) and the illustrative configs in docs/examples.</summary>
internal static class AppLogFixtures
{
    public static string Path(params string[] parts) => System.IO.Path.Combine([AppContext.BaseDirectory, "fixtures", "customlogs", .. parts]);

    public static string ExamplePath(string file) => System.IO.Path.Combine(AppContext.BaseDirectory, "examples", file);

    public static AppLogSourceOptions Source(string? preset = null, string? pattern = null, string? timeZone = "UTC") =>
        new() { Name = "test", Folder = "C:\\logs", Preset = preset, Pattern = pattern, TimeZone = timeZone };

    /// <summary>docs/examples/example-archiver.json, bound as the agent binds agent.json, reading the archiver fixture.</summary>
    public static AppLogSourceOptions ExampleArchiver()
    {
        var source = AppLogCli.Bind((JsonObject)JsonNode.Parse(File.ReadAllText(ExamplePath("example-archiver.json")))!);
        source.Folder = Path("archiver");
        source.TimeZone = "UTC";
        return source;
    }
}
