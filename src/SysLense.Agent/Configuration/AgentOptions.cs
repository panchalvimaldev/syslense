namespace SysLense.Agent.Configuration;

/// <summary>Agent configuration (section <c>SysLense</c> of appsettings.json / %ProgramData%\SysLense\agent.json).</summary>
internal sealed class AgentOptions
{
    public const string SectionName = "SysLense";

    /// <summary>Data folder; default %ProgramData%\SysLense. Relative paths are resolved against the exe folder.</summary>
    public string? DataDirectory { get; set; }

    public StorageOptions Storage { get; set; } = new();

    public ApiOptions Api { get; set; } = new();

    public CollectorsOptions Collectors { get; set; } = new();
}

internal sealed class StorageOptions
{
    public int RetentionDays { get; set; } = 14;

    public long MaxSizeMb { get; set; } = 2048;

    public int MaintenanceIntervalMinutes { get; set; } = 10;
}

internal sealed class ApiOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>IP address to bind; 0.0.0.0 = all interfaces (the installer's firewall rule restricts remote subnets).</summary>
    public string BindAddress { get; set; } = "0.0.0.0";

    public int Port { get; set; } = 7444;

    /// <summary>Thumbprint of the server certificate in LocalMachine\My (created by <c>syslense-agent install</c>).</summary>
    public string? CertificateThumbprint { get; set; }

    /// <summary>Development only: use an in-memory self-signed certificate when no thumbprint is configured.</summary>
    public bool AllowEphemeralCertificate { get; set; }

    /// <summary>Hex SHA-256 of the API key. Only the hash is stored on the Agent.</summary>
    public string? ApiKeySha256 { get; set; }

    /// <summary>If non-empty, clients must present a TLS client certificate with one of these thumbprints.</summary>
    public IList<string> ClientCertificateThumbprints { get; } = [];

    public int RequestsPerMinute { get; set; } = 120;

    public int DefaultPageSize { get; set; } = 500;

    public int MaxPageSize { get; set; } = 5000;
}

internal class CollectorOptions
{
    public bool Enabled { get; set; } = true;

    public int IntervalSeconds { get; set; }
}

internal sealed class ProcessesCollectorOptions : CollectorOptions
{
    public int Top { get; set; } = 10;
}

internal sealed class CollectorsOptions
{
    public CollectorOptions Counters { get; set; } = new() { IntervalSeconds = 5 };

    public CollectorOptions Network { get; set; } = new() { IntervalSeconds = 5 };

    public ProcessesCollectorOptions Processes { get; set; } = new() { IntervalSeconds = 60 };

    public CollectorOptions DiskSpace { get; set; } = new() { IntervalSeconds = 900 };

    public CollectorOptions HostSnapshot { get; set; } = new() { IntervalSeconds = 3600 };
}
