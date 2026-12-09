namespace SysLense.Agent.Cli;

/// <summary>A process to run: executable plus discrete arguments (never a shell string).</summary>
internal sealed record SystemCommand(string FileName, IReadOnlyList<string> Arguments)
{
    public override string ToString() => FileName + " " + string.Join(' ', Arguments.Select(a => a.Contains(' ', StringComparison.Ordinal) ? $"\"{a}\"" : a));
}

/// <summary>Builds the sc.exe commands used by install and uninstall. Pure, so they can be unit-tested.</summary>
internal static class SystemCommands
{
    public const string ServiceName = AgentInfo.ServiceName;

    public static SystemCommand CreateService(string exePath) =>
        new("sc.exe", ["create", ServiceName, "binPath=", BinPath(exePath), "start=", "delayed-auto",
            "DisplayName=", AgentInfo.DisplayName]);

    public static SystemCommand ReconfigureService(string exePath) =>
        new("sc.exe", ["config", ServiceName, "binPath=", BinPath(exePath), "start=", "delayed-auto",
            "DisplayName=", AgentInfo.DisplayName]);

    public static SystemCommand DescribeService() =>
        new("sc.exe", ["description", ServiceName, AgentInfo.Description]);

    /// <summary>Restart after 1 minute on the first two failures; reset the failure count after a day.</summary>
    public static SystemCommand ServiceRecovery() =>
        new("sc.exe", ["failure", ServiceName, "reset=", "86400", "actions=", "restart/60000/restart/60000//0"]);

    /// <summary>
    /// Gives the service its own SID (NT SERVICE\SysLenseAgent) in its token, so SQL Server can grant the read-only
    /// login to that SID instead of to the machine account (D-053).
    /// </summary>
    public static SystemCommand ServiceSidUnrestricted() => new("sc.exe", ["sidtype", ServiceName, "unrestricted"]);

    public static SystemCommand StartService() => new("sc.exe", ["start", ServiceName]);

    public static SystemCommand StopService() => new("sc.exe", ["stop", ServiceName]);

    public static SystemCommand DeleteService() => new("sc.exe", ["delete", ServiceName]);

    private static string BinPath(string exePath) => $"\"{exePath}\" run";
}
