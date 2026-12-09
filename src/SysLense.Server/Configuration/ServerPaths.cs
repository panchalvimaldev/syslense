namespace SysLense.Server.Configuration;

/// <summary>Well-known file locations of the Server.</summary>
internal static class ServerPaths
{
    /// <summary>%ProgramData%\SysLense\Server — default data folder.</summary>
    public static string MachineDirectory { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SysLense", "Server");

    public static string ResolveDataDirectory(string? configured)
    {
        if (string.IsNullOrWhiteSpace(configured))
        {
            return MachineDirectory;
        }

        return Path.GetFullPath(Environment.ExpandEnvironmentVariables(configured), AppContext.BaseDirectory);
    }

    /// <summary>Agent list and other machine settings written by the CLI; reloaded on change.</summary>
    public static string ConfigFile(string dataDirectory) => Path.Combine(dataDirectory, "server.json");

    public static string DatabaseFile(string dataDirectory) => Path.Combine(dataDirectory, "syslense.duckdb");

    public static string UiCertificateFile(string dataDirectory) => Path.Combine(dataDirectory, "ui-certificate.pfx.dpapi");
}
