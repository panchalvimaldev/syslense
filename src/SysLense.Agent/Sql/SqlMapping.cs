using SysLense.Core.Logs;
using SysLense.Core.Text;
using System.Globalization;
using System.Text;
using SysLense.Contracts.Payloads;

namespace SysLense.Agent.Sql;

/// <summary>Pure mapping from raw rows to payloads: redaction (SPEC §12), hashing and blocking analysis.</summary>
internal static class SqlMapping
{
    /// <summary>Requests at one sample time, with statement text redacted and head blockers marked.</summary>
    public static IReadOnlyList<SqlRequestSample> ToSamples(IReadOnlyList<RawRequest> rows, DateTime nowUtc)
    {
        var blocking = rows.Where(r => r.BlockingSessionId is > 0).Select(r => r.BlockingSessionId!.Value).ToHashSet();
        return rows.Select(r =>
        {
            var text = SqlTextRedactor.Redact(r.Text);
            return new SqlRequestSample(nowUtc, r.SessionId, r.Database, r.Status, r.Command?.Trim(), r.WaitType, r.WaitMs, r.BlockingSessionId,
                blocking.Contains(r.SessionId) && r.BlockingSessionId is null, r.CpuMs, r.ElapsedMs, r.LogicalReads, r.Writes, r.Dop, r.GrantedMemoryKb,
                r.QueryHash, text, SqlTextRedactor.Hash(text), r.ObjectName, Short(r.HostName), Short(r.ProgramName), Short(r.LoginName), r.OpenTransactions);
        }).ToList();
    }

    /// <summary>Plan cache deltas with their (redacted) statement texts.</summary>
    public static IReadOnlyList<SqlQueryStat> FromPlanCache(IReadOnlyList<PlanCacheDelta> deltas, IReadOnlyList<StatementText> texts)
    {
        var byKey = texts.ToDictionary(t => t.Key, StringComparer.Ordinal);
        return deltas.Select(d =>
        {
            var t = byKey.GetValueOrDefault(d.Representative.Key);
            return new SqlQueryStat(t?.Database, d.QueryHash, d.PlanHash, SqlTextRedactor.Redact(t?.Text), t?.ObjectName, d.Executions,
                Math.Round(d.CpuMs, 3), Math.Round(d.DurationMs, 3), Math.Round(d.MaxDurationMs, 3), d.LogicalReads, d.PhysicalReads, d.LogicalWrites, null);
        }).ToList();
    }

    /// <summary>Query Store rows of one database, keeping the union of the top <paramref name="top"/> by each measure.</summary>
    public static IReadOnlyList<SqlQueryStat> FromQueryStore(string database, IReadOnlyList<QueryStoreRow> rows, int top)
    {
        var keep = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ranking in new Func<QueryStoreRow, double>[] { r => r.CpuMs, r => r.DurationMs, r => r.LogicalReads, r => r.Executions })
        {
            foreach (var r in rows.OrderByDescending(ranking).Take(top))
            {
                keep.Add(r.QueryHash);
            }
        }

        return rows.Where(r => keep.Contains(r.QueryHash)).OrderByDescending(r => r.CpuMs).Select(r => new SqlQueryStat(database, r.QueryHash,
            r.PlanHash, SqlTextRedactor.Redact(r.Text), r.ObjectName, r.Executions, Math.Round(r.CpuMs, 3), Math.Round(r.DurationMs, 3),
            Math.Round(r.MaxDurationMs, 3), r.LogicalReads, r.PhysicalReads, r.LogicalWrites, r.QueryId)).ToList();
    }

    /// <summary>Whether a database is read for per-database data (indexes, Query Store, fragmentation).</summary>
    public static bool IncludeDatabase(SqlDatabaseRef db, IList<string> include, IList<string> exclude, bool includeSystem)
    {
        if (db.IsSystem && !includeSystem)
        {
            return false;
        }

        if (exclude.Any(x => string.Equals(x, db.Name, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        return include.Count == 0 || include.Any(x => string.Equals(x, db.Name, StringComparison.OrdinalIgnoreCase));
    }

    private static string? Short(string? value) => value is null ? null : SqlAgentFormat.Truncate(value.Trim(), 128);
}
