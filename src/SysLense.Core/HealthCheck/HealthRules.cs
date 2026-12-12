using System.Globalization;
using System.Text;
using SysLense.Core.Formatting;

namespace SysLense.Core.HealthCheck;

/// <summary>
/// The fixed rules of the health check (SPEC §6.2). Each rule reads check outputs from the <see cref="HealthContext"/>
/// and returns findings; thresholds come from <see cref="HealthSettings"/>. Rules never change anything: scripts are
/// text for the user to review. Generic: no rule knows any particular application, database, table, URL or job.
/// </summary>
public static partial class HealthRules
{
    /// <summary>Every rule, in report order for findings of the same severity.</summary>
    private static readonly (string Id, Func<HealthContext, IEnumerable<Finding>> Rule)[] s_rules =
    [
        (MaxMemoryRule, SqlMaxMemory),
        (MemoryPressureRule, MemoryPressure),
        (PageLifeRule, PageLifeDrops),
        (CpuBurstRule, CpuBursts),
        (StormRule, RequestStorms),
        (TogetherRule, CalledTogether),
        (ScannerRule, Scanners),
        (JobFailingRule, FailingJobs),
        (JobHistoryRule, ShortJobHistory),
        (JobOverlapRule, OverlappingJobs),
        (BusinessHoursJobRule, JobsInBusinessHours),
        (BackupMaintenanceRule, FullBackupWithMaintenance),
        (MaintenanceRule, MaintenanceTooMuch),
        (SiblingIndexRule, SiblingIndexMissing),
        (TempIndexRule, TemporaryNamedIndexes),
        (UnusedIndexRule, UnusedIndexes),
        (HeapRule, ForwardedHeaps),
        (DiskRule, DiskFilling),
        (SlowQueryRule, SlowQueries),
        (IisFieldsRule, IisLogFields),
        (QueryStoreRule, QueryStoreOff),
        (SupportRule, EndOfSupport),
    ];

    /// <summary>The rule ids, in order.</summary>
    public static IReadOnlyList<string> Ids { get; } = [.. s_rules.Select(r => r.Id)];

    /// <summary>
    /// Runs every rule. A rule whose checks are unavailable finds nothing; a rule that fails is skipped and named in
    /// <paramref name="problems"/>, so one bad output never stops the report.
    /// </summary>
    public static IReadOnlyList<Finding> Evaluate(HealthContext context, ICollection<string>? problems = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        var findings = new List<(Finding Finding, int Order)>();
        for (var i = 0; i < s_rules.Length; i++)
        {
            try
            {
                findings.AddRange(s_rules[i].Rule(context).Select(f => (f, i)));
            }
            catch (Exception ex) when (ex is InvalidOperationException or FormatException or KeyNotFoundException or ArgumentException or OverflowException)
            {
                problems?.Add($"Rule {s_rules[i].Id} could not be evaluated: {ex.Message}");
            }
        }

        return [.. findings.GroupBy(f => f.Finding.Key, StringComparer.Ordinal).Select(g => g.First())
            .OrderBy(f => f.Finding.Severity).ThenBy(f => f.Order).Select(f => f.Finding)];
    }

    // ------------------------------------------------------------------ helpers

    private static string Key(string rule, params string?[] subject) => rule + "|" + string.Join("|", subject.Select(s => s ?? string.Empty));

    private static string N(double value, string? unit = null) => Units.Number(value, unit);

    private static string C(long value) => Units.Count(value);

    private static string B(double bytes) => Units.Bytes(bytes);

    private static string Ms(double ms) => Units.Milliseconds(ms);

    private static string Pct(double value) => Units.Number(value, "%");

    private static string Inv(FormattableString text) => FormattableString.Invariant(text);

    private static string Plural(long n, string one, string many) => n == 1 ? $"1 {one}" : $"{C(n)} {many}";

    /// <summary>"a, b and c".</summary>
    private static string List(IEnumerable<string> items)
    {
        var list = items.ToList();
        return list.Count switch
        {
            0 => string.Empty,
            1 => list[0],
            _ => string.Join(", ", list.Take(list.Count - 1)) + " and " + list[^1],
        };
    }

    /// <summary>A quoted SQL Server identifier: [name] with ] doubled.</summary>
    internal static string Q(string name) => "[" + name.Replace("]", "]]", StringComparison.Ordinal) + "]";

    /// <summary>A two-part name, [schema].[table], from "schema.table" (or a bare table in dbo).</summary>
    internal static string QTable(string table)
    {
        var dot = table.IndexOf('.', StringComparison.Ordinal);
        return dot < 0 ? Q("dbo") + "." + Q(table) : Q(table[..dot]) + "." + Q(table[(dot + 1)..]);
    }

    /// <summary>A Unicode SQL string literal.</summary>
    internal static string Lit(string text) => "N'" + text.Replace("'", "''", StringComparison.Ordinal) + "'";

    /// <summary>A column list for CREATE INDEX: "a, b DESC" → "[a], [b] DESC".</summary>
    internal static string Columns(string columns) => string.Join(", ", columns.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(c => c.EndsWith(" DESC", StringComparison.OrdinalIgnoreCase) ? Q(c[..^5].Trim()) + " DESC" : Q(c)));

    /// <summary>A conventional index name: IX_Table_Key1_Key2 (at most 128 characters).</summary>
    internal static string IndexName(string table, string keyColumns)
    {
        var bare = table.Contains('.', StringComparison.Ordinal) ? table[(table.IndexOf('.', StringComparison.Ordinal) + 1)..] : table;
        var keys = keyColumns.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(k => k.EndsWith(" DESC", StringComparison.OrdinalIgnoreCase) ? k[..^5].Trim() : k).Take(3);
        var name = new StringBuilder("IX_").Append(bare);
        foreach (var k in keys)
        {
            name.Append('_').Append(k);
        }

        var text = new string(name.ToString().Where(ch => char.IsLetterOrDigit(ch) || ch == '_').ToArray());
        return text.Length > 128 ? text[..128] : text;
    }

    /// <summary>The first <paramref name="max"/> characters of a text on one line.</summary>
    private static string Clip(string? text, int max = 160)
    {
        var line = string.Join(' ', (text ?? string.Empty).Split((char[])['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        while (line.Contains("  ", StringComparison.Ordinal))
        {
            line = line.Replace("  ", " ", StringComparison.Ordinal);
        }

        return line.Length <= max ? line : line[..max] + "…";
    }

    private static string DaysText(double days) => days < 1.5 ? "1 day" : Inv($"{days:0} days");

    /// <summary>A day count per day of usage-counter history: reads since SQL Server start / days since start.</summary>
    private static double PerDay(double count, DateTime? sinceUtc, DateTime? atUtc) =>
        sinceUtc is { } s && atUtc is { } a ? count / Math.Max(1, (a - s).TotalDays) : count;

    private static string Ordinal(int n) => n.ToString(CultureInfo.InvariantCulture);
}
