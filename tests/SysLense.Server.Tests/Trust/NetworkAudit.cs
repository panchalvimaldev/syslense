using System.Collections.Concurrent;
using System.Diagnostics.Tracing;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace SysLense.Server.Tests.Trust;

/// <summary>
/// Records, process-wide, every network attempt the .NET runtime reports through its own telemetry: socket connects
/// (<c>System.Net.Sockets</c>), DNS lookups (<c>System.Net.NameResolution</c>) and HTTP requests (<c>System.Net.Http</c>).
/// Anything that does not stay on this machine is an outbound attempt (SPEC §11.3).
/// </summary>
internal sealed class NetworkAudit : EventListener
{
    private static readonly string[] s_sources = ["System.Net.Sockets", "System.Net.NameResolution", "System.Net.Http"];

    // Field initialisers run before the base constructor, which may already call OnEventSourceCreated.
    private readonly ConcurrentQueue<string> _connects = new();
    private readonly ConcurrentQueue<string> _lookups = new();
    private readonly ConcurrentQueue<string> _requests = new();
    private readonly ConcurrentQueue<string> _stacks = new();
    private readonly Lazy<IReadOnlySet<IPAddress>> _local = new(LocalAddresses);

    /// <summary>For each outbound connect: the target and the call stack that made it.</summary>
    public IReadOnlyCollection<string> OutboundConnectStacks => _stacks;

    /// <summary>Socket connect targets, as the runtime formats them (family:size:{bytes}).</summary>
    public IReadOnlyCollection<string> Connects => _connects;

    /// <summary>Host names looked up.</summary>
    public IReadOnlyCollection<string> Lookups => _lookups;

    /// <summary>HTTP request hosts.</summary>
    public IReadOnlyCollection<string> RequestHosts => _requests;

    /// <summary>Every attempt that leaves this machine, described for the assertion message.</summary>
    public IReadOnlyList<string> OutboundAttempts()
    {
        var local = LocalAddresses();
        var names = LocalNames();
        var outbound = new List<string>();
        outbound.AddRange(_connects.Where(c => !IsLocalSocketAddress(c, local)).Select(c => "connect to " + c));
        outbound.AddRange(_lookups.Where(h => !IsLocalHost(h, names, local)).Select(h => "DNS lookup of " + h));
        outbound.AddRange(_requests.Where(h => !IsLocalHost(h, names, local)).Select(h => "HTTP request to " + h));
        return outbound;
    }

    protected override void OnEventSourceCreated(EventSource eventSource)
    {
        if (s_sources.Contains(eventSource.Name))
        {
            EnableEvents(eventSource, EventLevel.Verbose);
        }
    }

    protected override void OnEventWritten(EventWrittenEventArgs eventData)
    {
        var first = eventData.Payload is { Count: > 0 } p ? p[0]?.ToString() : null;
        switch (eventData.EventSource.Name, eventData.EventName)
        {
            case ("System.Net.Sockets", "ConnectStart") when first is not null:
                _connects.Enqueue(first);
                if (!IsLocalSocketAddress(first, _local.Value))
                {
                    // The event is raised on the connecting thread: its stack names the code that connected.
                    _stacks.Enqueue($"{first}{Environment.NewLine}{Environment.StackTrace}");
                }

                break;
            case ("System.Net.NameResolution", "ResolutionStart") when first is not null:
                _lookups.Enqueue(first);
                break;
            case ("System.Net.Http", "RequestStart") when eventData.Payload is { Count: > 1 } r && r[1]?.ToString() is { } host:
                _requests.Enqueue(host);
                break;
        }
    }

    /// <summary>
    /// Parses the runtime's SocketAddress text: <c>InterNetwork:16:{port,port,a,b,c,d,…}</c> or
    /// <c>InterNetworkV6:28:{port,port,flow×4,address×16,scope×4}</c>. Unix sockets are local; anything unreadable is not.
    /// </summary>
    internal static bool IsLocalSocketAddress(string text, IReadOnlySet<IPAddress> local)
    {
        var family = text.Split(':', 2)[0];
        if (family == nameof(AddressFamily.Unix))
        {
            return true;
        }

        var open = text.IndexOf('{', StringComparison.Ordinal);
        var close = text.IndexOf('}', StringComparison.Ordinal);
        if (open < 0 || close < open)
        {
            return false;
        }

        var bytes = text[(open + 1)..close].Split(',').Select(b => byte.Parse(b, CultureInfo.InvariantCulture)).ToArray();
        IPAddress? address = family switch
        {
            nameof(AddressFamily.InterNetwork) when bytes.Length >= 6 => new IPAddress(bytes.AsSpan(2, 4)),
            nameof(AddressFamily.InterNetworkV6) when bytes.Length >= 22 => new IPAddress(bytes.AsSpan(6, 16)),
            _ => null,
        };
        return address is not null && IsLocal(address, local);
    }

    private static bool IsLocalHost(string host, HashSet<string> names, IReadOnlySet<IPAddress> local) =>
        names.Contains(host) || (IPAddress.TryParse(host.Trim('[', ']'), out var ip) && IsLocal(ip, local));

    private static bool IsLocal(IPAddress address, IReadOnlySet<IPAddress> local)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        return IPAddress.IsLoopback(address) || local.Contains(address);
    }

    /// <summary>Addresses assigned to this machine's own interfaces (a connection to them never leaves it).</summary>
    internal static IReadOnlySet<IPAddress> LocalAddresses()
    {
        var set = new HashSet<IPAddress> { IPAddress.Any, IPAddress.IPv6Any };
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            foreach (var a in nic.GetIPProperties().UnicastAddresses)
            {
                set.Add(a.Address.IsIPv4MappedToIPv6 ? a.Address.MapToIPv4() : a.Address);
            }
        }

        return set;
    }

    private static HashSet<string> LocalNames()
    {
        // "" is how the runtime asks for this machine's own addresses (Dns.GetHostEntry("")); Windows answers it locally.
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "", "localhost", Environment.MachineName, Dns.GetHostName() };
        var domain = IPGlobalProperties.GetIPGlobalProperties().DomainName;
        if (!string.IsNullOrEmpty(domain))
        {
            names.Add($"{Environment.MachineName}.{domain}");
            names.Add($"{Dns.GetHostName()}.{domain}");
        }

        return names;
    }
}
