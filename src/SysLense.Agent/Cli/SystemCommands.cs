namespace SysLense.Agent.Cli;

/// <summary>A process to run: executable plus discrete arguments (never a shell string).</summary>
internal sealed record SystemCommand(string FileName, IReadOnlyList<string> Arguments)
{
    public override string ToString() => FileName + " " + string.Join(' ', Arguments.Select(a => a.Contains(' ', StringComparison.Ordinal) ? $"\"{a}\"" : a));
}

/// <summary>A Windows service of SysLense.</summary>
internal sealed record ServiceDefinition(string Name, string DisplayName, string Description)
{
    public static ServiceDefinition Agent { get; } = new(AgentInfo.ServiceName, AgentInfo.DisplayName, AgentInfo.Description);

    /// <summary>The App. Its name must match the one the App registers with (<c>ServerHost.ServiceName</c>).</summary>
    public static ServiceDefinition App { get; } = new("SysLenseServer", "SysLense App",
        "Stores what the SysLense Agent collects on this server and shows the health check in a local web page.");
}

/// <summary>Builds the sc.exe commands used by install and uninstall. Pure, so they can be unit-tested.</summary>
internal static class SystemCommands
{
    public static SystemCommand CreateService(ServiceDefinition service, string exePath) =>
        new("sc.exe", ["create", service.Name, "binPath=", BinPath(exePath), "start=", "delayed-auto",
            "DisplayName=", service.DisplayName]);

    public static SystemCommand ReconfigureService(ServiceDefinition service, string exePath) =>
        new("sc.exe", ["config", service.Name, "binPath=", BinPath(exePath), "start=", "delayed-auto",
            "DisplayName=", service.DisplayName]);

    public static SystemCommand DescribeService(ServiceDefinition service) =>
        new("sc.exe", ["description", service.Name, service.Description]);

    /// <summary>Restart after 1 minute on the first two failures; reset the failure count after a day.</summary>
    public static SystemCommand ServiceRecovery(ServiceDefinition service) =>
        new("sc.exe", ["failure", service.Name, "reset=", "86400", "actions=", "restart/60000/restart/60000//0"]);

    /// <summary>
    /// Gives the service its own SID (NT SERVICE\SysLenseAgent) in its token, so SQL Server can grant the read-only
    /// login to that SID instead of to the machine account (D-053).
    /// </summary>
    public static SystemCommand ServiceSidUnrestricted(ServiceDefinition service) => new("sc.exe", ["sidtype", service.Name, "unrestricted"]);

    public static SystemCommand StartService(ServiceDefinition service) => new("sc.exe", ["start", service.Name]);

    public static SystemCommand StopService(ServiceDefinition service) => new("sc.exe", ["stop", service.Name]);

    public static SystemCommand DeleteService(ServiceDefinition service) => new("sc.exe", ["delete", service.Name]);

    private static string BinPath(string exePath) => $"\"{exePath}\" run";
}
