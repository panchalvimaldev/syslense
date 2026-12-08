using System.Globalization;

namespace SysLense.Agent.Cli;

/// <summary>A process to run: executable plus discrete arguments (never a shell string).</summary>
internal sealed record SystemCommand(string FileName, IReadOnlyList<string> Arguments)
{
    public override string ToString() => FileName + " " + string.Join(' ', Arguments.Select(a => a.Contains(' ', StringComparison.Ordinal) ? $"\"{a}\"" : a));
}

/// <summary>Builds the sc.exe / netsh commands used by install and uninstall. Pure, so they can be unit-tested.</summary>
internal static class SystemCommands
{
    public const string ServiceName = AgentInfo.ServiceName;
    public const string FirewallRuleName = "SysLense-Agent-API";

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

    public static SystemCommand StartService() => new("sc.exe", ["start", ServiceName]);

    public static SystemCommand StopService() => new("sc.exe", ["stop", ServiceName]);

    public static SystemCommand DeleteService() => new("sc.exe", ["delete", ServiceName]);

    public static SystemCommand DeleteFirewallRule() =>
        new("netsh.exe", ["advfirewall", "firewall", "delete", "rule", "name=" + FirewallRuleName]);

    /// <summary>Inbound TCP allow rule for the API port, restricted to the given remote subnet, for this program only.</summary>
    public static SystemCommand AddFirewallRule(string exePath, int port, Cidr remoteSubnet) =>
        new("netsh.exe",
        [
            "advfirewall", "firewall", "add", "rule",
            "name=" + FirewallRuleName,
            "dir=in",
            "action=allow",
            "protocol=TCP",
            "localport=" + port.ToString(CultureInfo.InvariantCulture),
            "remoteip=" + remoteSubnet,
            "program=" + exePath,
            "profile=any",
            "enable=yes",
        ]);

    private static string BinPath(string exePath) => $"\"{exePath}\" run";
}
