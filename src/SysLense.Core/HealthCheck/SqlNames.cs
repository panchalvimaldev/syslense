using System.Text.RegularExpressions;

namespace SysLense.Core.HealthCheck;

/// <summary>Finds database and object names in SQL text, so they can be anonymised even when no check listed them.</summary>
public static partial class SqlNames
{
    private static readonly HashSet<string> s_notNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "select", "set", "statistics", "values", "inserted", "deleted", "openjson", "openrowset", "openquery", "with", "top", "if", "exists", "as",
        "sys", "dbo", "information_schema", "master", "msdb", "tempdb", "model",
    };

    /// <summary>
    /// The names after FROM, JOIN, INTO, UPDATE, TABLE, EXEC and DATABASE, and everything written as <c>dbo.name</c>.
    /// Variables, temporary tables and system objects are left out.
    /// </summary>
    public static IEnumerable<NamedEntity> Find(string? sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            yield break;
        }

        foreach (Match m in Reference().Matches(sql))
        {
            var parts = Part().Matches(m.Groups["name"].Value).Select(p => p.Value.Trim('[', ']', '"')).ToList();
            if (parts.Count == 0 || parts.Any(p => string.Equals(p, "sys", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var isDatabase = m.Groups["db"].Success;
            if (IsName(parts[^1]))
            {
                yield return new NamedEntity(isDatabase ? NameKinds.Database : NameKinds.Table, parts[^1]);
            }

            if (!isDatabase && parts.Count == 3 && IsName(parts[0]))
            {
                yield return new NamedEntity(NameKinds.Database, parts[0]);
            }
        }
    }

    private static bool IsName(string part) => part.Length > 0 && part[0] is not ('@' or '#') && !s_notNames.Contains(part);

    [GeneratedRegex("""\b(?:(?<db>DATABASE)|FROM|JOIN|INTO|UPDATE|TABLE|EXEC(?:UTE)?)\s+(?<name>(?:\[[^\]]+\]|"[^"]+"|[\w$#@]+)(?:\s*\.\s*(?:\[[^\]]+\]|"[^"]+"|[\w$#@]+))*)|(?<![\w\].])\[?dbo\]?\s*\.\s*(?<name>\[[^\]]+\]|[\w$#@]+)""",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex Reference();

    [GeneratedRegex("""\[[^\]]+\]|"[^"]+"|[\w$#@]+""", RegexOptions.CultureInvariant)]
    private static partial Regex Part();
}
