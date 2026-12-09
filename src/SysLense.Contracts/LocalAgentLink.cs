namespace SysLense.Contracts;

/// <summary>
/// How the App finds the Agent installed on the same server (SPEC §2, the default and only supported setup):
/// it reads the Agent's machine configuration for the API port, the certificate thumbprint and the API key, which
/// <c>syslense-agent install</c> stores DPAPI-protected (LocalMachine) in a folder only Administrators and SYSTEM can
/// read. No key is ever printed or typed.
/// </summary>
public static class LocalAgentLink
{
    /// <summary>Default port of the Agent's pull API.</summary>
    public const int DefaultPort = 7444;

    /// <summary>Key, under <c>SysLense:Api</c> in agent.json, holding the API key protected for the App.</summary>
    public const string ProtectedKeySetting = "LocalApiKeyProtected";

    /// <summary>DPAPI entropy for SysLense machine secrets shared by the Agent and the App.</summary>
    public const string SecretEntropy = "SysLense.Server.Secrets.v1";

    /// <summary>%ProgramData%\SysLense\agent.json, the Agent's machine configuration.</summary>
    public static string DefaultConfigFile { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SysLense", "agent.json");
}
