using System.Text.RegularExpressions;

namespace SysLense.Core.Toolbox;

/// <summary>What a probed URL path looks for (SPEC §5 <c>iis_scanners</c>). Generic patterns only.</summary>
public static partial class ScannerPaths
{
    /// <summary>Backup, archive or database dump files.</summary>
    public const string Backup = "backup";
    /// <summary>Hidden files and folders (.git, .env, web.config).</summary>
    public const string Hidden = "hidden";
    /// <summary>Well-known admin pages of other platforms.</summary>
    public const string Admin = "admin";

    /// <summary>File extensions of backups, archives and database dumps that should never be served.</summary>
    public static IReadOnlyList<string> BackupExtensions { get; } =
        [".bak", ".back", ".backup", ".bk", ".old", ".orig", ".save", ".swp", ".tmp", ".zip", ".rar", ".7z", ".tar", ".gz", ".tgz", ".bz2",
         ".sql", ".mdf", ".ldf", ".dump", ".db", ".sqlite"];

    /// <summary>The kind of probe, or null for an ordinary path.</summary>
    public static string? Classify(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        var p = path.ToLowerInvariant();
        if (BackupExtensions.Any(e => p.EndsWith(e, StringComparison.Ordinal)) || BackupWord().IsMatch(p))
        {
            return Backup;
        }

        if (HiddenSegment().IsMatch(p) || p.EndsWith("web.config", StringComparison.Ordinal))
        {
            return Hidden;
        }

        return AdminPath().IsMatch(p) ? Admin : null;
    }

    [GeneratedRegex(@"(^|/)[^/]*(backup|bak|dump|archive)[^/]*\.[a-z0-9]{1,4}$", RegexOptions.CultureInvariant)]
    private static partial Regex BackupWord();

    [GeneratedRegex(@"(^|/)\.(git|svn|hg|env|aws|ssh|htaccess|htpasswd|ds_store|vscode|idea)(/|$)", RegexOptions.CultureInvariant)]
    private static partial Regex HiddenSegment();

    [GeneratedRegex(@"(^|/)(wp-admin|wp-login\.php|phpmyadmin|pma|admin\.php|xmlrpc\.php|cgi-bin|\.well-known/security\.txt$)", RegexOptions.CultureInvariant)]
    private static partial Regex AdminPath();
}

/// <summary>File extensions an IIS server should refuse to serve (SPEC §5 <c>iis_config</c>: risky extensions not filtered).</summary>
public static class RiskyExtensions
{
    /// <summary>Backup and archive extensions plus configuration, log and script files.</summary>
    public static IReadOnlyList<string> All { get; } = ScannerPaths.BackupExtensions.Concat([".config", ".log", ".env", ".ps1", ".bat", ".cmd"]).ToList();

    /// <summary>
    /// The risky extensions that are served: those not denied, or all of them but the allowed-listed ones when
    /// <paramref name="allowUnlisted"/> is false (IIS then serves only listed extensions).
    /// </summary>
    public static IReadOnlyList<string> NotFiltered(IReadOnlyCollection<string> denied, IReadOnlyCollection<string> allowed, bool allowUnlisted)
    {
        ArgumentNullException.ThrowIfNull(denied);
        ArgumentNullException.ThrowIfNull(allowed);
        return allowUnlisted
            ? [.. All.Where(e => !denied.Contains(e, StringComparer.OrdinalIgnoreCase))]
            : [.. All.Where(e => allowed.Contains(e, StringComparer.OrdinalIgnoreCase) && !denied.Contains(e, StringComparer.OrdinalIgnoreCase))];
    }
}

/// <summary>Index names that look temporary (SPEC §5 <c>sql_index_usage</c>): generic patterns, never specific names.</summary>
public static partial class IndexNames
{
    /// <summary>True for names like <c>tmp_ix</c>, <c>IX_Temp1</c>, <c>_dta_index_…</c>, <c>missing_index_12</c>, <c>test_idx</c>, <c>index_copy</c>.</summary>
    public static bool LooksTemporary(string? name) => name is not null && Temporary().IsMatch(name);

    [GeneratedRegex(@"(^|[_\s])(te?mp|test|dta|missing_index|copy|old|new|delete ?me|todo|bak)(\d+|[_\s]|$)|^_dta_|^missing_index", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Temporary();
}

/// <summary>A run of a job (or anything with a start and an end).</summary>
public sealed record TimedRun(string Name, DateTime StartUtc, DateTime EndUtc);

/// <summary>Two runs that were running at the same time.</summary>
public sealed record RunOverlap(TimedRun First, TimedRun Second, TimeSpan Overlap);

/// <summary>Overlap detection (SPEC §5 <c>sql_jobs</c>: overlaps).</summary>
public static class Overlaps
{
    /// <summary>Pairs of runs of different names that overlap by at least <paramref name="minOverlap"/>, longest overlap first.</summary>
    public static IReadOnlyList<RunOverlap> Find(IEnumerable<TimedRun> runs, TimeSpan minOverlap, int top)
    {
        var sorted = runs.Where(r => r.EndUtc > r.StartUtc).OrderBy(r => r.StartUtc).ToList();
        var result = new List<RunOverlap>();
        for (var i = 0; i < sorted.Count; i++)
        {
            for (var j = i + 1; j < sorted.Count && sorted[j].StartUtc < sorted[i].EndUtc; j++)
            {
                if (string.Equals(sorted[i].Name, sorted[j].Name, StringComparison.Ordinal))
                {
                    continue;
                }

                var overlap = (sorted[i].EndUtc < sorted[j].EndUtc ? sorted[i].EndUtc : sorted[j].EndUtc) - sorted[j].StartUtc;
                if (overlap >= minOverlap)
                {
                    result.Add(new RunOverlap(sorted[i], sorted[j], overlap));
                }
            }
        }

        return [.. result.OrderByDescending(o => o.Overlap).ThenBy(o => o.First.StartUtc).Take(top)];
    }
}
