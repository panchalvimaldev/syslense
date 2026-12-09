using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SysLense.Contracts.Payloads;

namespace SysLense.Agent.Events;

/// <summary>An event as read from a channel, before classification and redaction.</summary>
/// <param name="Level">Raw level: 1 Critical, 2 Error, 3 Warning, 4 Information, 0 LogAlways, 5 Verbose.</param>
/// <param name="Properties">Event data values in order (used for the subject; never stored as such).</param>
/// <param name="Message">Rendered message, or null if the provider's message file is missing.</param>
internal sealed record RawEvent(
    string Channel,
    long RecordId,
    DateTime TimestampUtc,
    string Provider,
    int EventId,
    byte? Level,
    IReadOnlyList<string?> Properties,
    string? Message);

/// <summary>
/// Decides which events are collected and what they are about (SPEC §5.4). Classification uses provider names and
/// event ids only — never message text — so it works on every Windows display language.
/// </summary>
internal static partial class EventClassifier
{
    /// <summary>Informational events worth collecting (all critical, error and warning events are collected).</summary>
    internal static readonly IReadOnlyDictionary<string, int[]> NotableInformational = new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["EventLog"] = [6005, 6006, 6008],
        ["User32"] = [1074, 1076],
        ["Microsoft-Windows-Kernel-General"] = [12, 13],
        ["Microsoft-Windows-Kernel-Power"] = [41, 109],
        ["Microsoft-Windows-WAS"] = [5074, 5075, 5076, 5077, 5078, 5079, 5080, 5081, 5117, 5186],
        ["Microsoft-Windows-WindowsUpdateClient"] = [19],
        ["MsiInstaller"] = [1033, 1034, 11707, 11724],
        ["Service Control Manager"] = [7045],
    };

    private static readonly string[] s_diskProviders =
        ["disk", "ntfs", "microsoft-windows-ntfs", "volmgr", "volsnap", "microsoft-windows-storport", "storport", "stornvme", "storahci",
         "microsoft-windows-stornvme", "microsoft-windows-storahci", "microsoft-windows-disk", "microsoft-windows-volmgr", "cdrom",
         "microsoft-windows-diskdiagnostic", "microsoft-windows-storagespaces-driver", "partmgr", "microsoft-windows-partition"];

    /// <summary>
    /// XPath for the channel query: critical/error/warning events, notable informational ones, and either events after
    /// <paramref name="afterRecordId"/> or (when null) events from the last <paramref name="backfill"/>.
    /// </summary>
    public static string BuildQuery(long? afterRecordId, TimeSpan backfill)
    {
        var sb = new StringBuilder("*[System[(Level=1 or Level=2 or Level=3");
        foreach (var (provider, ids) in NotableInformational)
        {
            sb.Append(" or (Provider[@Name='").Append(provider).Append("'] and (")
              .AppendJoin(" or ", ids.Select(i => "EventID=" + i.ToString(CultureInfo.InvariantCulture)))
              .Append("))");
        }

        sb.Append(')');
        if (afterRecordId is { } after)
        {
            sb.Append(CultureInfo.InvariantCulture, $" and EventRecordID > {after}");
        }
        else
        {
            sb.Append(CultureInfo.InvariantCulture, $" and TimeCreated[timediff(@SystemTime) <= {(long)backfill.TotalMilliseconds}]");
        }

        return sb.Append("]]").ToString();
    }

    /// <summary>True if the event is one the query selects (sources that cannot filter, e.g. tests and fixtures).</summary>
    public static bool IsCollected(string provider, int eventId, byte? level) =>
        level is 1 or 2 or 3 || (NotableInformational.TryGetValue(provider, out var ids) && ids.Contains(eventId));

    public static string Level(byte? level) => level switch
    {
        1 => WindowsEventLevels.Critical,
        2 => WindowsEventLevels.Error,
        3 => WindowsEventLevels.Warning,
        _ => WindowsEventLevels.Information,
    };

    public static string Category(string provider, int eventId)
    {
        var p = provider.ToLowerInvariant();
        switch (p)
        {
            case "eventlog":
                return eventId switch
                {
                    6008 => WindowsEventCategories.UnexpectedShutdown,
                    6006 => WindowsEventCategories.Shutdown,
                    6005 => WindowsEventCategories.Startup,
                    _ => WindowsEventCategories.Other,
                };
            case "microsoft-windows-kernel-power":
                return eventId switch
                {
                    41 => WindowsEventCategories.UnexpectedShutdown,
                    109 => WindowsEventCategories.Shutdown,
                    _ => WindowsEventCategories.Other,
                };
            case "microsoft-windows-kernel-general":
                return eventId switch
                {
                    12 => WindowsEventCategories.Startup,
                    13 => WindowsEventCategories.Shutdown,
                    _ => WindowsEventCategories.Other,
                };
            case "user32":
                return WindowsEventCategories.Shutdown;
            case "service control manager":
                return eventId is 7045 or 7040 ? WindowsEventCategories.Change : WindowsEventCategories.Service;
            case "application error" or "application hang" or "windows error reporting":
                return WindowsEventCategories.AppCrash;
            case "microsoft-windows-windowsupdateclient" or "msiinstaller" or "microsoft-windows-servicing" or "microsoft-windows-restartmanager":
                return WindowsEventCategories.Change;
        }

        if (s_diskProviders.Contains(p) || p.StartsWith("iastor", StringComparison.Ordinal) || p.StartsWith("lsi_", StringComparison.Ordinal)
            || p.StartsWith("megasas", StringComparison.Ordinal))
        {
            return WindowsEventCategories.Disk;
        }

        if (p.StartsWith("microsoft-windows-resource-exhaustion", StringComparison.Ordinal))
        {
            return WindowsEventCategories.Resource;
        }

        if (p.Contains(".net", StringComparison.Ordinal) || p.StartsWith("asp.net", StringComparison.Ordinal))
        {
            return WindowsEventCategories.DotNet;
        }

        if (p is "was" or "microsoft-windows-was" || p.Contains("w3svc", StringComparison.Ordinal) || p.StartsWith("microsoft-windows-iis", StringComparison.Ordinal)
            || p.StartsWith("iis ", StringComparison.Ordinal) || p.StartsWith("iis-", StringComparison.Ordinal))
        {
            return WindowsEventCategories.Iis;
        }

        return SqlInstance(provider) is not null ? WindowsEventCategories.Sql : WindowsEventCategories.Other;
    }

    /// <summary>The SQL Server instance an event source belongs to (MSSQLSERVER, MSSQL$X, SQLSERVERAGENT, SQLAgent$X), or null.</summary>
    public static string? SqlInstance(string provider)
    {
        if (provider.Equals("MSSQLSERVER", StringComparison.OrdinalIgnoreCase) || provider.Equals("SQLSERVERAGENT", StringComparison.OrdinalIgnoreCase))
        {
            return "MSSQLSERVER";
        }

        foreach (var prefix in (ReadOnlySpan<string>)["MSSQL$", "SQLAgent$"])
        {
            if (provider.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && provider.Length > prefix.Length)
            {
                return provider[prefix.Length..];
            }
        }

        return null;
    }

    /// <summary>What the event is about (application pool, service, application or SQL instance), from event data.</summary>
    public static string? Subject(string provider, int eventId, IReadOnlyList<string?> properties)
    {
        string? P(int i) => i < properties.Count && !string.IsNullOrWhiteSpace(properties[i]) ? properties[i]!.Trim() : null;

        var subject = Category(provider, eventId) switch
        {
            WindowsEventCategories.AppCrash when provider.Equals("Application Error", StringComparison.OrdinalIgnoreCase)
                || provider.Equals("Application Hang", StringComparison.OrdinalIgnoreCase) => P(0),
            WindowsEventCategories.Service or WindowsEventCategories.Change when provider.Equals("Service Control Manager", StringComparison.OrdinalIgnoreCase) =>
                eventId is 7009 or 7011 ? P(1) : P(0),
            WindowsEventCategories.Iis when provider.Contains("WAS", StringComparison.OrdinalIgnoreCase) =>
                // Recycle events start with the worker process id, then the pool; most others start with the pool.
                P(0) is { } first && long.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out _) ? P(1) : P(0),
            WindowsEventCategories.DotNet when P(0) is { } data && DotNetApplication().Match(data) is { Success: true } m => m.Groups[1].Value,
            WindowsEventCategories.Sql => SqlInstance(provider),
            _ => null,
        };

        return subject is { Length: > 256 } ? subject[..256] : subject;
    }

    [GeneratedRegex(@"Application:\s*(\S+)", RegexOptions.CultureInvariant)]
    private static partial Regex DotNetApplication();
}
