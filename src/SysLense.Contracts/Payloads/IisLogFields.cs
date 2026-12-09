namespace SysLense.Contracts.Payloads;

/// <summary>
/// W3C field names and the IIS <c>logExtFileFlags</c> flag that enables each. Shared by the Agent (reading
/// applicationHost.config) and Core (writing the exact fix for IIS-CFG-001).
/// </summary>
public static class IisLogFields
{
    /// <summary>Flags in the order IIS writes their fields.</summary>
    public static IReadOnlyList<(string Flag, string Field)> All { get; } =
    [
        ("Date", "date"), ("Time", "time"), ("SiteName", "s-sitename"), ("ComputerName", "s-computername"), ("ServerIP", "s-ip"),
        ("Method", "cs-method"), ("UriStem", "cs-uri-stem"), ("UriQuery", "cs-uri-query"), ("ServerPort", "s-port"),
        ("UserName", "cs-username"), ("ClientIP", "c-ip"), ("ProtocolVersion", "cs-version"), ("UserAgent", "cs(User-Agent)"),
        ("Cookie", "cs(Cookie)"), ("Referer", "cs(Referer)"), ("Host", "cs-host"), ("HttpStatus", "sc-status"),
        ("HttpSubStatus", "sc-substatus"), ("Win32Status", "sc-win32-status"), ("BytesSent", "sc-bytes"), ("BytesRecv", "cs-bytes"),
        ("TimeTaken", "time-taken"),
    ];

    /// <summary>The IIS default when a site sets no flags.</summary>
    public const string DefaultFlags =
        "Date, Time, ClientIP, UserName, ServerIP, Method, UriStem, UriQuery, HttpStatus, Win32Status, TimeTaken, ServerPort, UserAgent, Referer, HttpSubStatus";

    /// <summary>Fields SysLense needs for full analysis (SPEC §5.2), with their flags.</summary>
    public static IReadOnlyList<(string Field, string Flag)> Useful { get; } =
    [
        ("time-taken", "TimeTaken"), ("sc-bytes", "BytesSent"), ("cs-bytes", "BytesRecv"), ("cs-host", "Host"),
    ];

    /// <summary>Field names enabled by a <c>logExtFileFlags</c> value, in IIS order.</summary>
    public static IEnumerable<string> FlagsToFields(string flags)
    {
        var set = flags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return All.Where(x => set.Contains(x.Flag)).Select(x => x.Field);
    }

    /// <summary>The flag for a standard field, or null for custom fields.</summary>
    public static string? FlagFor(string field) =>
        All.FirstOrDefault(x => string.Equals(x.Field, field, StringComparison.OrdinalIgnoreCase)).Flag;

    /// <summary>The useful fields absent from <paramref name="fields"/>.</summary>
    public static IReadOnlyList<string> MissingUseful(IEnumerable<string> fields)
    {
        var set = fields.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Useful.Where(u => !set.Contains(u.Field)).Select(u => u.Field).ToList();
    }
}
