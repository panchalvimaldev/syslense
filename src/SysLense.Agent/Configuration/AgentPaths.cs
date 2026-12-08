namespace SysLense.Agent.Configuration;

/// <summary>Well-known file locations of the Agent.</summary>
internal static class AgentPaths
{
    /// <summary>%ProgramData%\SysLense — default data folder and location of the machine config file.</summary>
    public static string MachineDirectory { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SysLense");

    /// <summary>Machine-level configuration written by <c>syslense-agent install</c>.</summary>
    public static string MachineConfigFile { get; } = Path.Combine(MachineDirectory, "agent.json");

    /// <summary>Resolves the configured data folder.</summary>
    public static string ResolveDataDirectory(AgentOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.DataDirectory))
        {
            return MachineDirectory;
        }

        var expanded = Environment.ExpandEnvironmentVariables(options.DataDirectory);
        return Path.GetFullPath(expanded, AppContext.BaseDirectory);
    }

    /// <summary>Path of the SQLite buffer inside the data folder.</summary>
    public static string DatabaseFile(string dataDirectory) => Path.Combine(dataDirectory, "agent.db");
}
