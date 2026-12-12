using System.Text.Json;
using System.Text.Json.Nodes;

namespace SysLense.Agent.Cli;

/// <summary>
/// The data folders of an installed SysLense. No services, registry or certificates here, so all of it can be tested
/// on temporary folders. The program files are Setup's job.
/// </summary>
internal static class ProductFiles
{
    public const string AppFolder = "App";
    public const string AppExe = "syslense-server.exe";

    /// <summary>Opens the web page; the Start menu shortcut points to it.</summary>
    public const string Shortcut = "SysLense.url";

    private static readonly string[] s_agentData = ["agent.db", "agent.db-wal", "agent.db-shm"];
    private static readonly string[] s_appData = ["syslense.duckdb", "syslense.duckdb.wal", "server.json", "ui-certificate.pfx.dpapi"];

    /// <summary>
    /// Deletes the data. The machine folder belongs to SysLense and goes completely; from folders the user chose
    /// (<c>DataDirectory</c>), only SysLense's own files are deleted. Returns the folders it deleted from.
    /// </summary>
    public static IReadOnlyList<string> RemoveData(string machineDirectory, string? agentDirectory, string? appDirectory)
    {
        var done = new List<string>();
        RemoveOwnFiles(agentDirectory, s_agentData);
        RemoveOwnFiles(appDirectory, s_appData);
        if (Directory.Exists(machineDirectory))
        {
            DeleteDirectory(machineDirectory);
            done.Add(machineDirectory);
        }

        return done;

        void RemoveOwnFiles(string? directory, string[] files)
        {
            if (directory is null || !Directory.Exists(directory) || IsInside(directory, machineDirectory))
            {
                return;
            }

            foreach (var file in files)
            {
                File.Delete(Path.Combine(directory, file));
            }

            DeleteDirectory(Path.Combine(directory, "syslense.duckdb.tmp"));
            DeleteIfEmpty(directory);
            done.Add(directory);
        }
    }

    /// <summary>The <c>SysLense:DataDirectory</c> of a settings file as a full path, or null when it is not set.</summary>
    public static string? ConfiguredDataDirectory(string settingsFile, string baseDirectory)
    {
        if (!File.Exists(settingsFile))
        {
            return null;
        }

        var root = JsonNode.Parse(File.ReadAllText(settingsFile),
            documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        return root?["SysLense"]?["DataDirectory"] is JsonValue v && v.TryGetValue<string>(out var path) && !string.IsNullOrWhiteSpace(path)
            ? Path.GetFullPath(Environment.ExpandEnvironmentVariables(path), baseDirectory)
            : null;
    }

    /// <summary>True when <paramref name="path"/> is <paramref name="directory"/> or below it.</summary>
    public static bool IsInside(string path, string directory)
    {
        static string Normal(string p) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)) + Path.DirectorySeparatorChar;
        return Normal(path).StartsWith(Normal(directory), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Deletes a folder, waiting up to 10 seconds for a process that just stopped to let go of its files.</summary>
    private static void DeleteDirectory(string path)
    {
        for (var attempt = 1; Directory.Exists(path); attempt++)
        {
            try
            {
                Directory.Delete(path, recursive: true);
                return;
            }
            catch (Exception ex) when (attempt < 20 && (ex is IOException or UnauthorizedAccessException))
            {
                Thread.Sleep(500);
            }
        }
    }

    private static void DeleteIfEmpty(string path)
    {
        if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
        {
            Directory.Delete(path);
        }
    }
}
