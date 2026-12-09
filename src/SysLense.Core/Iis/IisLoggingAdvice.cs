using SysLense.Contracts.Payloads;

namespace SysLense.Core.Iis;

/// <summary>An explainable recommendation with an exact script the user can review and run themselves.</summary>
/// <param name="RuleId">Rule identifier (SPEC §8).</param>
/// <param name="Title">One-line summary.</param>
/// <param name="Impact">What SysLense cannot analyse until it is fixed, one line per missing field.</param>
/// <param name="Script">The fix. SysLense never runs it.</param>
public sealed record FixAdvice(string RuleId, string Title, IReadOnlyList<string> Impact, string Script);

/// <summary>IIS-CFG-001: useful W3C fields not logged (SPEC §5.2, §8).</summary>
public static class IisLoggingAdvice
{
    /// <summary>The rule this advice belongs to.</summary>
    public const string RuleId = "IIS-CFG-001";

    private static readonly Dictionary<string, string> s_impact = new(StringComparer.OrdinalIgnoreCase)
    {
        ["time-taken"] = "time-taken: no response times, so slow requests and request-time attribution cannot be analysed.",
        ["sc-bytes"] = "sc-bytes: no response sizes, so outbound bandwidth, sizing and small-response storms cannot be measured.",
        ["cs-bytes"] = "cs-bytes: no request sizes, so upload traffic cannot be measured.",
        ["cs-host"] = "cs-host: no host header, so traffic for different host names on the same site cannot be told apart.",
    };

    /// <summary>
    /// Advice for one site, or null if nothing useful is missing. The script keeps every standard field the site
    /// already logs and adds the missing ones (custom fields are configured separately and are not affected).
    /// </summary>
    public static FixAdvice? ForSite(string siteName, IReadOnlyCollection<string> configuredFields, IReadOnlyCollection<string> missingFields)
    {
        ArgumentNullException.ThrowIfNull(siteName);
        ArgumentNullException.ThrowIfNull(configuredFields);
        ArgumentNullException.ThrowIfNull(missingFields);
        if (missingFields.Count == 0)
        {
            return null;
        }

        var wanted = configuredFields.Concat(missingFields)
            .Select(IisLogFields.FlagFor)
            .OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var flags = string.Join(',', IisLogFields.All.Where(x => wanted.Contains(x.Flag)).Select(x => x.Flag));

        // appcmd quoting: a double quote cannot appear inside the argument; IIS site names never need one.
        var name = siteName.Replace("\"", string.Empty, StringComparison.Ordinal);
        var script = $"""
            REM {RuleId}: log {string.Join(", ", missingFields)} for site "{name}".
            REM Run in an elevated command prompt. IIS applies it without a restart and writes a new #Fields header.
            REM Review first: the list below keeps every field the site already logs.
            %windir%\system32\inetsrv\appcmd.exe set site /site.name:"{name}" /logFile.logExtFileFlags:"{flags}"
            """;

        return new FixAdvice(
            RuleId,
            $"IIS site \"{siteName}\" does not log {string.Join(", ", missingFields)}",
            missingFields.Select(f => s_impact.GetValueOrDefault(f, f)).ToList(),
            script);
    }
}
