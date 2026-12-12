using SysLense.Core.HealthCheck;

namespace SysLense.Server.Configuration;

/// <summary>Server configuration (section <c>SysLense</c> of appsettings.json and &lt;data&gt;\server.json).</summary>
internal sealed class ServerOptions
{
    public const string SectionName = "SysLense";

    /// <summary>Data folder; default %ProgramData%\SysLense\Server. Relative paths resolve against the exe folder.</summary>
    public string? DataDirectory { get; set; }

    public UiOptions Ui { get; set; } = new();

    /// <summary>The Agent on this server, which the App imports from (SPEC §2). Found automatically by default.</summary>
    public LocalAgentOptions Agent { get; set; } = new();

    public IngestOptions Ingest { get; set; } = new();

    public RetentionOptions Retention { get; set; } = new();

    public StorageOptions Storage { get; set; } = new();

    public ToolboxOptions Toolbox { get; set; } = new();

    /// <summary>Health check: business hours, rule thresholds and the optional daily run (SPEC §6). Editable in Settings.</summary>
    public HealthSettings Health { get; set; } = new();
}

/// <summary>Values of <see cref="UiOptions.Authentication"/>.</summary>
internal static class UiAuthentication
{
    public const string Windows = "Windows";
    public const string None = "None";

    /// <summary>The local Administrators group (S-1-5-32-544): who may use the UI when no group is configured.</summary>
    public const string AdministratorsSid = "S-1-5-32-544";
}

internal sealed class UiOptions
{
    /// <summary>Bind address of the web UI. Loopback unless <see cref="AllowRemote"/>.</summary>
    public string BindAddress { get; set; } = "127.0.0.1";

    public int Port { get; set; } = 7443;

    /// <summary>Optional certificate in LocalMachine\My or CurrentUser\My; otherwise a self-signed one is generated.</summary>
    public string? CertificateThumbprint { get; set; }

    /// <summary>Allow a non-loopback bind address (LAN access, SPEC §8). Needs <see cref="Authentication"/> = Windows.</summary>
    public bool AllowRemote { get; set; }

    /// <summary>
    /// "Windows" (default): every page needs a Windows sign-in (Negotiate) by a member of <see cref="AllowedGroups"/>.
    /// "None": no sign-in; only allowed on a loopback address.
    /// </summary>
    public string Authentication { get; set; } = UiAuthentication.Windows;

    /// <summary>
    /// Who may open the UI: Windows groups or users, as SIDs or names (DOMAIN\Name). Empty means the local
    /// Administrators group. Members count even when User Account Control filters the group out of their token.
    /// </summary>
    public string[] AllowedGroups { get; set; } = [];

    /// <summary>Serve the developer page /dev/toolbox. Off by default; always on in the Development environment.</summary>
    public bool DevToolbox { get; set; }
}

/// <summary>
/// The local Agent. Everything is read from the Agent's agent.json (port, certificate, API key stored for the App);
/// the other settings only override that, e.g. for development.
/// </summary>
internal sealed class LocalAgentOptions
{
    /// <summary>Set to false to stop importing (collected data is kept).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The Agent's configuration file; default %ProgramData%\SysLense\agent.json.</summary>
    public string? ConfigFile { get; set; }

    /// <summary>Override: base URL; default https://127.0.0.1:&lt;Agent's Api:Port&gt;.</summary>
    public string? Url { get; set; }

    /// <summary>Override: pinned TLS certificate thumbprint; default the Agent's Api:CertificateThumbprint.</summary>
    public string? CertificateThumbprint { get; set; }

    /// <summary>Override: API key protected with DPAPI (LocalMachine), base64; default the Agent's Api:LocalApiKeyProtected.</summary>
    public string? ApiKeyProtected { get; set; }

    public int? PullIntervalSeconds { get; set; }
}

internal sealed class IngestOptions
{
    public int DefaultPullIntervalSeconds { get; set; } = 120;

    public int PageSize { get; set; } = 1000;

    /// <summary>Back-pressure: pages per cycle; the rest is pulled in the next (immediate) cycle.</summary>
    public int MaxPagesPerCycle { get; set; } = 20;

    public int RequestTimeoutSeconds { get; set; } = 60;
}

internal sealed class RetentionOptions
{
    /// <summary>Days of data kept (SPEC §4: 45 days by default). Older data is deleted.</summary>
    public int Days { get; set; } = 45;

    /// <summary>Most space the App's database may use (SPEC §4: size-capped); the oldest days are deleted first.</summary>
    public int MaxSizeMb { get; set; } = 2048;

    public int IntervalHours { get; set; } = 6;
}

internal sealed class StorageOptions
{
    /// <summary>DuckDB memory limit.</summary>
    public int MemoryLimitMb { get; set; } = 1024;

    /// <summary>DuckDB worker threads (0 = DuckDB default).</summary>
    public int Threads { get; set; }
}

/// <summary>The resolved connection to the local Agent (see <see cref="Agents.LocalAgent"/>).</summary>
internal sealed class AgentConfig
{
    /// <summary>Key of the Agent's data in the store.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>The server's name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Base URL, e.g. https://127.0.0.1:7444.</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>Pinned TLS certificate: SHA-1 or SHA-256 hex thumbprint.</summary>
    public string CertificateThumbprint { get; set; } = string.Empty;

    /// <summary>API key protected with DPAPI (LocalMachine), base64.</summary>
    public string ApiKeyProtected { get; set; } = string.Empty;

    public int? PullIntervalSeconds { get; set; }

    public bool Enabled { get; set; } = true;
}

/// <summary>Toolbox check settings (SPEC §5; DECISIONS D-093).</summary>
internal sealed class ToolboxOptions
{
    /// <summary>iis_scanners: a client is a scanner with at least this many 404s within <see cref="ScannerWindowMinutes"/>,</summary>
    public int ScannerMinNotFound { get; set; } = 50;

    /// <summary>and at least this percentage of its requests in that period answered 404.</summary>
    public int ScannerMinNotFoundPct { get; set; } = 80;

    /// <summary>Length of the sliding period for the scanner rule.</summary>
    public int ScannerWindowMinutes { get; set; } = 10;

    /// <summary>iis_requests_window: a request storm is one client calling one URL at least this many times within <see cref="StormWindowMinutes"/>.</summary>
    public int StormMinCalls { get; set; } = 300;

    /// <summary>Length of the sliding period for request storms.</summary>
    public int StormWindowMinutes { get; set; } = 10;

    /// <summary>iis_requests_window: two URLs count as "called together" only when both were called in at least this many minutes.</summary>
    public int TogetherMinMinutes { get; set; } = 30;
}
