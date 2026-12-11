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
}

internal sealed class UiOptions
{
    /// <summary>Bind address of the web UI. Loopback unless <see cref="AllowRemote"/> (no UI authentication yet).</summary>
    public string BindAddress { get; set; } = "127.0.0.1";

    public int Port { get; set; } = 7443;

    /// <summary>Optional certificate in LocalMachine\My or CurrentUser\My; otherwise a self-signed one is generated.</summary>
    public string? CertificateThumbprint { get; set; }

    /// <summary>Allow a non-loopback bind address. Refused until UI authentication exists (see DECISIONS D-034).</summary>
    public bool AllowRemote { get; set; }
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
