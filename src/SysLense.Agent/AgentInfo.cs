namespace SysLense.Agent;

internal static class AgentInfo
{
    /// <summary>Windows service (key) name. Installed services depend on it: do not change.</summary>
    public const string ServiceName = "SysLenseAgent";

    public const string DisplayName = "SysLense Agent";

    public const string Description =
        "Collects read-only performance and log data for SysLense and serves it to the SysLense App on this server (127.0.0.1 only).";
}
