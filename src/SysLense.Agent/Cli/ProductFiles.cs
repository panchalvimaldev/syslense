using System.Text.Json;
using System.Text.Json.Nodes;

namespace SysLense.Agent.Cli;

/// <summary>
/// The files of an installed SysLense: the program folder (as laid out in the release zip) and the data folders.
/// No services, registry or certificates here, so all of it can be tested on temporary folders.
/// </summary>
internal static class ProductFiles
{
    public const string AgentFolder = "Agent";
    public const string AppFolder = "App";
    public const string AgentExe = "syslense-agent.exe";
    public const string AppExe = "syslense-server.exe";
    public const string Launcher = "syslense.cmd";

    private static readonly string[] s_folders = [AgentFolder, AppFolder];
    private static readonly string[] s_rootFiles = [Launcher, "README.md", "LICENSE", "SECURITY.md", "THIRD-PARTY-NOTICES.md"];
    private static readonly string[] s_agentData = ["agent.db", "agent.db-wal", "agent.db-shm"];
    private static readonly string[] s_appData = ["syslense.duckdb", "syslense.duckdb.wal", "server.json", "ui-certificate.pfx.dpapi"];

    /// <summary>%ProgramFiles%\SysLense. Only administrators can write there, so nobody else can replace what the services run.</summary>
    public static string InstallDirectory { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "SysLense");

    /// <summary>The package folder this executable runs from (the parent of <c>Agent</c>), or null when it is not a package.</summary>
    public static string? FindPackage(string baseDirectory)
    {
        var root = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDirectory)));
        return root is not null
            && File.Exists(Path.Combine(root, AgentFolder, AgentExe))
            && File.Exists(Path.Combine(root, AppFolder, AppExe))
            && File.Exists(Path.Combine(root, Launcher))
            ? root
            : null;
    }

    /// <summary>
    /// Copies the package into the program folder. New files are copied next to the old ones first, so a failed copy
    /// (disk full) leaves the installed version as it was. The services must be stopped.
    /// </summary>
    public static void Deploy(string package, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var folder in s_folders)
        {
            var staged = Path.Combine(target, folder + ".new");
            DeleteDirectory(staged);
            CopyDirectory(Path.Combine(package, folder), staged);
        }

        foreach (var folder in s_folders)
        {
            var final = Path.Combine(target, folder);
            DeleteDirectory(final);
            Directory.Move(Path.Combine(target, folder + ".new"), final);
        }

        foreach (var file in s_rootFiles.Where(f => File.Exists(Path.Combine(package, f))))
        {
            File.Copy(Path.Combine(package, file), Path.Combine(target, file), overwrite: true);
        }
    }

    /// <summary>Deletes what <see cref="Deploy"/> put in the program folder, and the folder itself when nothing else is in it.</summary>
    public static void RemoveProgram(string target)
    {
        if (!Directory.Exists(target))
        {
            return;
        }

        foreach (var folder in s_folders)
        {
            DeleteDirectory(Path.Combine(target, folder));
            DeleteDirectory(Path.Combine(target, folder + ".new"));
        }

        foreach (var file in s_rootFiles)
        {
            File.Delete(Path.Combine(target, file));
        }

        DeleteIfEmpty(target);
    }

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

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(source, directory)));
        }

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            File.Copy(file, Path.Combine(target, Path.GetRelativePath(source, file)), overwrite: true);
        }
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
