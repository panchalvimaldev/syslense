using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SysLense.Core.HealthCheck;

/// <summary>
/// The Anonymise option (SPEC §6.3): server, instance, site, host, database, table, index and user names and IP
/// addresses are replaced by generic labels ("server-1", "database-2", "ip-3") everywhere in the report: texts,
/// evidence, scripts and charts. The same name always gets the same label within one report.
/// </summary>
public sealed partial class Anonymiser
{
    private readonly List<(Regex Pattern, string Label)> _names = [];
    private readonly Dictionary<string, string> _ips = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Words that are not names even when an instance, schema or database is called that way.</summary>
    private static readonly HashSet<string> s_generic = new(StringComparer.OrdinalIgnoreCase)
    {
        "sql", "server", "sqlserver", "mssqlserver", "sqlexpress", "iis", "windows", "dbo", "master", "msdb", "tempdb", "model", "default", "local", "(local)", "localhost",
    };

    /// <summary>
    /// Ordinary words that are also used as names (a table "Users", a client machine "WEB"): replaced only where they are
    /// written as an identifier, so the report's own sentences stay readable.
    /// </summary>
    private static readonly HashSet<string> s_words = new(StringComparer.OrdinalIgnoreCase)
    {
        "web", "app", "api", "user", "users", "table", "index", "job", "jobs", "log", "logs", "memory", "disk", "network", "database", "data",
        "query", "queries", "backup", "backups", "site", "sites", "client", "clients", "host", "event", "events", "report", "reports", "time", "page",
        "pages", "process", "session", "sessions", "system", "test", "status", "file", "files", "request", "requests", "service", "run", "runs", "name", "the",
    };

    private static readonly string[] s_priority =
        [NameKinds.Server, NameKinds.Instance, NameKinds.Site, NameKinds.Database, NameKinds.Table, NameKinds.Index, NameKinds.Host, NameKinds.User, NameKinds.Ip];

    /// <summary>A map for <paramref name="names"/>: longer names are replaced first, so "Orders" inside "OrdersArchive" keeps its own label.</summary>
    public Anonymiser(IEnumerable<NamedEntity> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        var counters = new Dictionary<string, int>(StringComparer.Ordinal);
        var seen = new Dictionary<string, (string Label, string Kind, string Name)>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in names.Where(n => !string.IsNullOrWhiteSpace(n.Name) && n.Name.Trim().Length >= 2 && !s_generic.Contains(n.Name.Trim()))
            .OrderBy(n => Array.IndexOf(s_priority, n.Kind) is var i and >= 0 ? i : s_priority.Length))
        {
            var name = n.Name.Trim();
            if (n.Kind == NameKinds.Ip)
            {
                IpLabel(name);
                continue;
            }

            if (seen.ContainsKey(name))
            {
                continue;
            }

            var number = counters[n.Kind] = counters.GetValueOrDefault(n.Kind) + 1;
            seen[name] = (string.Create(CultureInfo.InvariantCulture, $"{n.Kind}-{number}"), n.Kind, name);
        }

        // Whole names only: not inside a longer word ("Shop" stays in "Shopping") but inside identifiers joined by _ or . ("IX_Orders_Date").
        foreach (var (label, kind, name) in seen.Values.OrderByDescending(v => v.Name.Length))
        {
            // Two-letter names ("HR") and ordinary words only in their own case; a table, index, machine or user with an ordinary word
            // as its name only where it is written as an identifier: dbo.Users, [Users], FROM Users.
            var word = s_words.Contains(name);
            var identifierOnly = word && (kind is NameKinds.Table or NameKinds.Index or NameKinds.Host or NameKinds.User);
            var options = RegexOptions.CultureInvariant | (name.Length == 2 || (word && !identifierOnly) ? RegexOptions.None : RegexOptions.IgnoreCase);
            var before = identifierOnly ? @"(?<=[.\[\\]|\b(?:FROM|JOIN|INTO|UPDATE|TABLE|DATABASE)\s)" : "(?<![A-Za-z0-9])";
            _names.Add((new Regex($"{before}{Regex.Escape(name)}(?![A-Za-z0-9])", options), label));
        }
    }

    /// <summary>Text with every known name and every IP address replaced.</summary>
    public string Apply(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text ?? string.Empty;
        }

        var result = Ipv4().Replace(text, m => IpLabel(m.Value));
        result = Ipv6Candidate().Replace(result, m => IsIpv6(m.Value) ? IpLabel(m.Value) : m.Value);
        foreach (var (pattern, label) in _names)
        {
            result = pattern.Replace(result, label);
        }

        return result;
    }

    /// <summary>An anonymised copy of a report: every string in it is passed through <see cref="Apply(string?)"/>, and the names list is emptied.</summary>
    public HealthReport Apply(HealthReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var node = JsonSerializer.SerializeToNode(report, ReportJson.Options)!;
        Walk(node);
        var copy = node.Deserialize<HealthReport>(ReportJson.Options)!;
        return copy with { Names = [], Anonymised = true };
    }

    /// <summary>A report anonymised with its own names.</summary>
    public static HealthReport Anonymise(HealthReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        return report.Anonymised ? report : new Anonymiser(report.Names).Apply(report);
    }

    /// <summary>Only the names that occur in the report, so a large schema does not bloat every saved report.</summary>
    public static IReadOnlyList<NamedEntity> UsedNames(HealthReport report, IEnumerable<NamedEntity> names)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(names);
        var texts = new StringBuilder();
        Collect(JsonSerializer.SerializeToNode(report with { Names = [] }, ReportJson.Options)!, texts);
        var all = texts.ToString();
        return [.. names.Where(n => all.Contains(n.Name, StringComparison.OrdinalIgnoreCase))];
    }

    private static void Collect(JsonNode node, StringBuilder texts)
    {
        foreach (var child in node is JsonObject obj ? obj.Select(p => p.Value) : node.AsArray())
        {
            if (child is JsonValue v)
            {
                if (v.TryGetValue<string>(out var s))
                {
                    texts.AppendLine(s);
                }
            }
            else if (child is not null)
            {
                Collect(child, texts);
            }
        }
    }

    private void Walk(JsonNode node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, value) in obj.ToList())
                {
                    if (value is JsonValue v && v.TryGetValue<string>(out var s))
                    {
                        // Ids, kinds and time zones are not names; times stay as they are.
                        obj[key] = key is "id" or "kind" or "rule" or "severity" or "state" or "trigger" or "timeZoneId" or "scriptLanguage" or "unit"
                            || key.EndsWith("Utc", StringComparison.Ordinal) ? s : Apply(s);
                    }
                    else if (value is not null)
                    {
                        Walk(value);
                    }
                }

                break;
            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    if (array[i] is JsonValue v && v.TryGetValue<string>(out var s))
                    {
                        array[i] = Apply(s);
                    }
                    else if (array[i] is { } child)
                    {
                        Walk(child);
                    }
                }

                break;
        }
    }

    private string IpLabel(string ip)
    {
        if (!_ips.TryGetValue(ip, out var label))
        {
            label = string.Create(CultureInfo.InvariantCulture, $"ip-{_ips.Count + 1}");
            _ips[ip] = label;
        }

        return label;
    }

    [GeneratedRegex(@"(?<![\d.])(?:25[0-5]|2[0-4]\d|1?\d?\d)(?:\.(?:25[0-5]|2[0-4]\d|1?\d?\d)){3}(?![\d.])", RegexOptions.CultureInvariant)]
    private static partial Regex Ipv4();

    /// <summary>A real address ("10:05:30" is a time, "::" alone is nothing).</summary>
    private static bool IsIpv6(string text) =>
        (text.Contains("::", StringComparison.Ordinal) || text.Count(c => c == ':') == 7) && text.Any(char.IsAsciiHexDigit) && System.Net.IPAddress.TryParse(text, out _);

    [GeneratedRegex(@"(?<![0-9A-Za-z:])[0-9A-Fa-f:]{3,39}(?![0-9A-Za-z:])", RegexOptions.CultureInvariant)]
    private static partial Regex Ipv6Candidate();
}

/// <summary>How reports are stored and copied: web JSON (camelCase), enums as strings.</summary>
public static class ReportJson
{
    /// <summary>The options.</summary>
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    /// <summary>The report as JSON.</summary>
    public static string Serialize(HealthReport report) => JsonSerializer.Serialize(report, Options);

    /// <summary>A report from JSON.</summary>
    public static HealthReport Deserialize(string json) => JsonSerializer.Deserialize<HealthReport>(json, Options)
        ?? throw new JsonException("The report is empty.");
}
