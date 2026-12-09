using System.Globalization;
using System.Text;
using SysLense.Contracts.Payloads;
using SysLense.Core.Iis;

namespace SysLense.Core.Sql;

/// <summary>SQL-CFG-001: Query Store off on user databases (SPEC §5.3, §8).</summary>
public static class QueryStoreAdvice
{
    /// <summary>The rule this advice belongs to.</summary>
    public const string RuleId = "SQL-CFG-001";

    /// <summary>
    /// Advice for an instance whose online, writable user databases have Query Store off, or null if none (or the
    /// version predates Query Store, SQL Server 2016 = 13).
    /// </summary>
    public static FixAdvice? ForInstance(SqlConfigPayload config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (config.MajorVersion < 13)
        {
            return null;
        }

        var off = config.Databases
            .Where(d => !d.IsSystem && !d.IsReadOnly && d.State == "ONLINE" && string.Equals(d.QueryStoreState, "OFF", StringComparison.OrdinalIgnoreCase))
            .Select(d => d.Name)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (off.Count == 0)
        {
            return null;
        }

        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"-- {RuleId}: enable Query Store on {off.Count} database(s) of {config.Instance}. Review, then run as a member of sysadmin or db_owner.");
        sb.AppendLine("-- Query Store keeps query plans and runtime statistics inside each database (typically 100–1000 MB).");
        foreach (var name in off)
        {
            var id = "[" + name.Replace("]", "]]", StringComparison.Ordinal) + "]";
            sb.AppendLine(CultureInfo.InvariantCulture, $"ALTER DATABASE {id} SET QUERY_STORE = ON;");
            sb.AppendLine(CultureInfo.InvariantCulture, $"ALTER DATABASE {id} SET QUERY_STORE (OPERATION_MODE = READ_WRITE, QUERY_CAPTURE_MODE = AUTO, MAX_STORAGE_SIZE_MB = 1000);");
        }

        return new FixAdvice(RuleId,
            $"Query Store is off on {off.Count} user database(s) of {config.Instance}",
            [
                "Without Query Store, query history is limited to plans still in the plan cache: regressions, plan changes and queries evicted by memory pressure are lost.",
                "Affected: " + string.Join(", ", off.Take(20)) + (off.Count > 20 ? $" and {off.Count - 20} more" : string.Empty),
            ],
            sb.ToString());
    }
}

/// <summary>An index present on a table in some databases but missing from the same table in others.</summary>
/// <param name="Schema">Table schema.</param>
/// <param name="Table">Table name.</param>
/// <param name="Signature">What makes two indexes the same: type, keys (in order), included columns, uniqueness and filter.</param>
/// <param name="KeyColumns">Key columns in order (descending keys end in " DESC").</param>
/// <param name="IncludedColumns">Included columns, or null.</param>
/// <param name="PresentIn">Databases whose table has the index.</param>
/// <param name="MissingIn">Databases with the same table but without the index.</param>
/// <param name="Names">Its names in the databases that have it (names may differ between clones).</param>
/// <param name="Reads">Seeks + scans + lookups since SQL Server start, summed over the databases that have it.</param>
public sealed record IndexDifference(
    string Schema,
    string Table,
    string Signature,
    string KeyColumns,
    string? IncludedColumns,
    IReadOnlyList<string> Names,
    IReadOnlyList<string> PresentIn,
    IReadOnlyList<string> MissingIn,
    long Reads);

/// <summary>
/// Schema comparison across databases of one instance (SPEC §5.3): for tables that exist in several databases
/// (multi-tenant clones), which nonclustered indexes exist in some but not others. Indexes are matched by definition,
/// not by name. Pure.
/// </summary>
public static class IndexComparison
{
    /// <summary>Differences, most-read first. Databases with no such table are not counted as missing it.</summary>
    public static IReadOnlyList<IndexDifference> Compare(IReadOnlyList<SqlIndexesPayload> databases)
    {
        ArgumentNullException.ThrowIfNull(databases);
        var tables = new Dictionary<(string Schema, string Table), Dictionary<string, List<SqlIndexInfo>>>();
        foreach (var db in databases)
        {
            foreach (var index in db.Indexes)
            {
                var key = (index.Schema.ToUpperInvariant(), index.Table.ToUpperInvariant());
                if (!tables.TryGetValue(key, out var byDb))
                {
                    tables[key] = byDb = new Dictionary<string, List<SqlIndexInfo>>(StringComparer.OrdinalIgnoreCase);
                }

                if (!byDb.TryGetValue(db.Database, out var list))
                {
                    byDb[db.Database] = list = [];
                }

                list.Add(index);
            }
        }

        var result = new List<IndexDifference>();
        foreach (var byDb in tables.Values.Where(t => t.Count >= 2))
        {
            var signatures = byDb
                .SelectMany(kv => kv.Value.Where(i => i.IndexId >= 1 && !i.IsDisabled && !i.IsPrimaryKey).Select(i => (Db: kv.Key, Index: i, Sig: Signature(i))))
                .GroupBy(x => x.Sig, StringComparer.Ordinal);
            foreach (var g in signatures)
            {
                var present = g.Select(x => x.Db).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(d => d, StringComparer.OrdinalIgnoreCase).ToList();
                var missing = byDb.Keys.Except(present, StringComparer.OrdinalIgnoreCase).OrderBy(d => d, StringComparer.OrdinalIgnoreCase).ToList();
                if (missing.Count == 0)
                {
                    continue;
                }

                var first = g.First().Index;
                result.Add(new IndexDifference(first.Schema, first.Table, g.Key, first.KeyColumns, first.IncludedColumns,
                    g.Select(x => x.Index.Name ?? "?").Distinct(StringComparer.OrdinalIgnoreCase).ToList(), present, missing,
                    g.Sum(x => x.Index.UserSeeks + x.Index.UserScans + x.Index.UserLookups)));
            }
        }

        return result.OrderByDescending(d => d.Reads).ThenBy(d => d.Table, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Definition identity of an index (case-insensitive column names, included columns as a set).</summary>
    public static string Signature(SqlIndexInfo index)
    {
        ArgumentNullException.ThrowIfNull(index);
        var includes = string.Join(", ", (index.IncludedColumns ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(c => c.ToUpperInvariant()).Order(StringComparer.Ordinal));
        return $"{index.Type}|{(index.IsUnique ? "U" : "")}|{index.KeyColumns.ToUpperInvariant()}|{includes}|{index.Filter}";
    }
}
