namespace SysLense.Agent;

internal static class AgentInfo
{
    /// <summary>Windows service (key) name. Installed services depend on it: do not change.</summary>
    public const string ServiceName = "SysLenseAgent";

    public const string DisplayName = "SysLense Agent";

    public const string Description =
        "Collects read-only performance and log data for SysLense and serves it to the SysLense server over HTTPS (LAN only).";
}
