using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.Win32;
using SysLense.Agent.Configuration;

namespace SysLense.Agent.Sql;

/// <summary>A resolved instance to monitor: where to connect and how.</summary>
/// <param name="Name">Instance name used in data.</param>
/// <param name="Server">Data source handed to SqlClient.</param>
/// <param name="Configured">Explicitly configured (vs discovered).</param>
/// <param name="IsLocal">Runs on this machine (error log file readable, local time zone applies).</param>
/// <param name="Problem">Why it cannot be connected to (e.g. only shared memory is enabled), or null.</param>
internal sealed record SqlInstanceTarget(string Name, string Server, bool Configured, bool IsLocal, SqlInstanceOptions Options, string? Problem);

/// <summary>Builds connections (managed networking only, D-052) and resolves configured plus discovered instances.</summary>
internal static class SqlTarget
{
    private static readonly byte[] s_entropy = "SysLense.Agent.Sql.v1"u8.ToArray();

    static SqlTarget() => UseManagedNetworking();

    /// <summary>
    /// SqlClient's native Windows networking DLL is not under an allowed licence, so it is not shipped (D-052).
    /// The managed implementation supports TCP and named pipes.
    /// </summary>
    public static void UseManagedNetworking() =>
        AppContext.SetSwitch("Switch.Microsoft.Data.SqlClient.UseManagedNetworkingOnWindows", true);

    /// <summary>Null if <paramref name="server"/> is usable with managed networking, else the reason.</summary>
    public static string? Validate(string? server)
    {
        if (string.IsNullOrWhiteSpace(server))
        {
            return "Server is required (e.g. tcp:sql01,1433 or sql01\\INSTANCE).";
        }

        var s = server.Trim();
        if (s.StartsWith("lpc:", StringComparison.OrdinalIgnoreCase) || s.StartsWith("(localdb)", StringComparison.OrdinalIgnoreCase))
        {
            return "Shared memory and (localdb) names are not supported; use tcp:host,port or a named pipe (np:\\\\.\\pipe\\...).";
        }

        return s.Length > 512 ? "Server is too long." : null;
    }

    /// <summary>The connection string for an instance. Secrets are decrypted here and never logged.</summary>
    public static string ConnectionString(SqlInstanceOptions o, int connectTimeoutSeconds = 15)
    {
        UseManagedNetworking();
        var b = new SqlConnectionStringBuilder
        {
            DataSource = DataSource(o.Server),
            InitialCatalog = "master",
            ApplicationName = "SysLense Agent",
            ApplicationIntent = ApplicationIntent.ReadOnly,
            ConnectTimeout = connectTimeoutSeconds,
            Pooling = true,
            MaxPoolSize = 4,
            TrustServerCertificate = o.TrustServerCertificate,
            Encrypt = o.Encrypt switch
            {
                "Mandatory" => SqlConnectionEncryptOption.Mandatory,
                "Strict" => SqlConnectionEncryptOption.Strict,
                _ => SqlConnectionEncryptOption.Optional,
            },
        };

        if (o.Authentication == "Sql")
        {
            b.UserID = o.UserName;
            b.Password = UnprotectPassword(o.PasswordProtected ?? string.Empty);
        }
        else
        {
            b.IntegratedSecurity = true;
        }

        return b.ConnectionString;
    }

    /// <summary>
    /// The data source handed to SqlClient. Managed networking mis-parses "np:\\host\pipe\..." (it reports a LocalDB
    /// runtime error), while the bare pipe path "\\host\pipe\..." connects as a named pipe, so the prefix is dropped (D-052).
    /// </summary>
    public static string DataSource(string server)
    {
        var s = server.Trim();
        return s.StartsWith(@"np:\\", StringComparison.OrdinalIgnoreCase) ? s[3..] : s;
    }

    public static string ProtectPassword(string password) =>
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(password), s_entropy, DataProtectionScope.LocalMachine));

    public static string UnprotectPassword(string protectedBase64) =>
        Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(protectedBase64), s_entropy, DataProtectionScope.LocalMachine));

    /// <summary>Configured instances plus (if enabled) instances installed on this machine that are not configured.</summary>
    public static IReadOnlyList<SqlInstanceTarget> Resolve(SqlCollectorOptions options, ISqlDiscovery discovery)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(discovery);
        var result = options.Instances.Where(i => i.Enabled)
            .Select(i => new SqlInstanceTarget(i.Name, i.Server, true, IsLocalServer(i.Server), i, Validate(i.Server)))
            .ToList();

        if (options.AutoDiscover)
        {
            foreach (var d in discovery.Discover())
            {
                if (options.Instances.Any(i => string.Equals(i.Name, d.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    continue; // Configured explicitly (possibly disabled).
                }

                var o = new SqlInstanceOptions { Name = d.Name, Server = d.Server ?? string.Empty };
                result.Add(new SqlInstanceTarget(d.Name, d.Server ?? string.Empty, false, true, o, d.Problem));
            }
        }

        return result;
    }

    /// <summary>True for loopback, this machine's name, "." and local pipes.</summary>
    public static bool IsLocalServer(string server)
    {
        var s = DataSource(server);
        if (s.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return s.StartsWith(@"\\.\", StringComparison.Ordinal) || s.StartsWith(@"\\" + Environment.MachineName + @"\", StringComparison.OrdinalIgnoreCase);
        }

        if (s.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase))
        {
            s = s[4..];
        }

        var host = s.Split([',', '\\'], 2)[0].Trim();
        return host is "." or "(local)" or "localhost" or "127.0.0.1" or "::1"
            || string.Equals(host, Environment.MachineName, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>A SQL Server instance installed on this machine.</summary>
/// <param name="Name">MSSQLSERVER for the default instance, else the instance name.</param>
/// <param name="Server">A data source managed networking can use, or null.</param>
/// <param name="Problem">Why no usable data source exists, or null.</param>
internal sealed record DiscoveredInstance(string Name, string? Server, string? Problem);

internal interface ISqlDiscovery
{
    IReadOnlyList<DiscoveredInstance> Discover();
}

/// <summary>
/// Finds local instances in the registry and derives a data source from their enabled protocols: TCP on the
/// configured or current dynamic port (no SQL Browser needed), else named pipes. Shared memory alone is not usable.
/// </summary>
internal sealed class RegistrySqlDiscovery : ISqlDiscovery
{
    private const string Root = @"SOFTWARE\Microsoft\Microsoft SQL Server";

    public IReadOnlyList<DiscoveredInstance> Discover()
    {
        using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var names = hklm.OpenSubKey(Root + @"\Instance Names\SQL");
        if (names is null)
        {
            return [];
        }

        var list = new List<DiscoveredInstance>();
        foreach (var name in names.GetValueNames())
        {
            if (names.GetValue(name) is not string id)
            {
                continue;
            }

            using var net = hklm.OpenSubKey($@"{Root}\{id}\MSSQLServer\SuperSocketNetLib");
            list.Add(FromProtocols(name, Read(net)));
        }

        return list;
    }

    /// <summary>Protocol settings of one instance, as read from the registry.</summary>
    internal sealed record Protocols(bool Tcp, string? TcpPort, string? TcpDynamicPort, bool NamedPipes, string? PipeName);

    /// <summary>Pure: chooses a data source for an instance from its protocol settings.</summary>
    internal static DiscoveredInstance FromProtocols(string name, Protocols p)
    {
        if (p.Tcp)
        {
            var port = FirstPort(p.TcpPort) ?? FirstPort(p.TcpDynamicPort);
            if (port is not null)
            {
                return new DiscoveredInstance(name, $"tcp:127.0.0.1,{port}", null);
            }
        }

        if (p.NamedPipes)
        {
            var pipe = string.IsNullOrWhiteSpace(p.PipeName)
                ? (name == "MSSQLSERVER" ? @"\\.\pipe\sql\query" : $@"\\.\pipe\MSSQL${name}\sql\query")
                : p.PipeName!;
            return new DiscoveredInstance(name, "np:" + pipe, null);
        }

        return new DiscoveredInstance(name, null, p.Tcp
            ? "TCP/IP is enabled but no port is known (the instance may be stopped). Set a static port, or enable Named Pipes."
            : "Only shared memory is enabled. Enable TCP/IP or Named Pipes for this instance in SQL Server Configuration Manager, then restart it.");
    }

    private static string? FirstPort(string? ports)
    {
        var first = ports?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        return int.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is > 0 and < 65536
            ? port.ToString(CultureInfo.InvariantCulture)
            : null;
    }

    private static Protocols Read(RegistryKey? net)
    {
        if (net is null)
        {
            return new Protocols(false, null, null, false, null);
        }

        using var tcp = net.OpenSubKey("Tcp");
        using var ipAll = net.OpenSubKey(@"Tcp\IPAll");
        using var np = net.OpenSubKey("Np");
        return new Protocols(
            Enabled(tcp),
            ipAll?.GetValue("TcpPort") as string,
            ipAll?.GetValue("TcpDynamicPorts") as string,
            Enabled(np),
            np?.GetValue("PipeName") as string);
    }

    private static bool Enabled(RegistryKey? key) => key?.GetValue("Enabled") is int i && i != 0;
}
