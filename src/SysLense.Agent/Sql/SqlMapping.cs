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

/// <summary>
/// Generates the T-SQL that creates the agent's read-only login (SPEC §12). SysLense only prints it: an administrator
/// reviews and runs it. It grants VIEW SERVER STATE, VIEW ANY DEFINITION, SELECT on the msdb job and backup tables and,
/// in each user database, a user with VIEW DATABASE STATE. Nothing is granted that allows changes.
/// </summary>
internal static class SqlSetupScript
{
    /// <summary>The service SID login of the agent service (needs <c>sc sidtype SysLenseAgent unrestricted</c>).</summary>
    public const string ServiceLogin = @"NT SERVICE\SysLenseAgent";

    internal static readonly string[] MsdbTables =
        ["sysjobs", "sysjobsteps", "sysjobhistory", "sysjobschedules", "sysschedules", "syscategories", "backupset", "backupmediafamily"];

    /// <param name="login">Windows login (DOMAIN\name or NT SERVICE\name) or SQL login name.</param>
    /// <param name="sqlLogin">Create a SQL login (password placeholder) instead of a Windows login.</param>
    public static string Generate(string login, bool sqlLogin)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(login);
        var id = "[" + login.Replace("]", "]]", StringComparison.Ordinal) + "]";
        var literal = "N'" + login.Replace("'", "''", StringComparison.Ordinal) + "'";

        // Inside the dynamic SQL string, quotes are doubled once more.
        var idInDynamic = id.Replace("'", "''", StringComparison.Ordinal);
        var literalInDynamic = literal.Replace("'", "''", StringComparison.Ordinal);

        var sb = new StringBuilder();
        sb.AppendLine("-- SysLense read-only monitoring login (SPEC §12). Review, then run as a member of sysadmin.");
        sb.AppendLine("-- Grants read permissions only. Re-run after creating new databases.");
        sb.AppendLine("USE [master];");
        sb.AppendLine(CultureInfo.InvariantCulture, $"IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = {literal})");
        sb.AppendLine(sqlLogin
            ? $"    CREATE LOGIN {id} WITH PASSWORD = N'<choose a strong password>', CHECK_POLICY = ON, DEFAULT_DATABASE = [master];"
            : $"    CREATE LOGIN {id} FROM WINDOWS WITH DEFAULT_DATABASE = [master];");
        sb.AppendLine(CultureInfo.InvariantCulture, $"GRANT VIEW SERVER STATE TO {id};");
        sb.AppendLine(CultureInfo.InvariantCulture, $"GRANT VIEW ANY DEFINITION TO {id};");
        sb.AppendLine("GO");
        sb.AppendLine("-- Index maintenance log (Ola Hallengren's dbo.CommandLog), where it exists.");
        sb.AppendLine("IF OBJECT_ID(N'dbo.CommandLog', N'U') IS NOT NULL");
        sb.AppendLine("BEGIN");
        sb.AppendLine(CultureInfo.InvariantCulture, $"    IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = {literal})");
        sb.AppendLine(CultureInfo.InvariantCulture, $"        CREATE USER {id} FOR LOGIN {id};");
        sb.AppendLine(CultureInfo.InvariantCulture, $"    EXEC (N'GRANT SELECT ON dbo.CommandLog TO {idInDynamic};');");
        sb.AppendLine("END");
        sb.AppendLine("GO");
        sb.AppendLine("USE [msdb];");
        sb.AppendLine(CultureInfo.InvariantCulture, $"IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = {literal})");
        sb.AppendLine(CultureInfo.InvariantCulture, $"    CREATE USER {id} FOR LOGIN {id};");
        foreach (var table in MsdbTables)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"GRANT SELECT ON dbo.{table} TO {id};");
        }

        sb.AppendLine(CultureInfo.InvariantCulture, $"IF OBJECT_ID(N'dbo.CommandLog', N'U') IS NOT NULL EXEC (N'GRANT SELECT ON dbo.CommandLog TO {idInDynamic};');");

        sb.AppendLine("GO");
        sb.AppendLine("-- Every online, writable user database: a user with VIEW DATABASE STATE (index usage, Query Store), and dbo.CommandLog where it exists.");
        sb.AppendLine("USE [master];");
        sb.AppendLine("DECLARE @db sysname, @sql nvarchar(max);");
        sb.AppendLine("DECLARE dbs CURSOR LOCAL FAST_FORWARD FOR");
        sb.AppendLine("    SELECT name FROM sys.databases WHERE database_id > 4 AND state = 0 AND is_read_only = 0;");
        sb.AppendLine("OPEN dbs;");
        sb.AppendLine("FETCH NEXT FROM dbs INTO @db;");
        sb.AppendLine("WHILE @@FETCH_STATUS = 0");
        sb.AppendLine("BEGIN");
        sb.AppendLine("    SET @sql = N'USE ' + QUOTENAME(@db) + N';");
        sb.AppendLine(CultureInfo.InvariantCulture, $"        IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = {literalInDynamic})");
        sb.AppendLine(CultureInfo.InvariantCulture, $"            CREATE USER {idInDynamic} FOR LOGIN {idInDynamic};");
        sb.AppendLine(CultureInfo.InvariantCulture, $"        GRANT VIEW DATABASE STATE TO {idInDynamic};");
        sb.AppendLine(CultureInfo.InvariantCulture, $"        IF OBJECT_ID(N''dbo.CommandLog'', N''U'') IS NOT NULL EXEC (N''GRANT SELECT ON dbo.CommandLog TO {idInDynamic.Replace("'", "''", StringComparison.Ordinal)};'');';");
        sb.AppendLine("    EXEC sys.sp_executesql @sql;");
        sb.AppendLine("    FETCH NEXT FROM dbs INTO @db;");
        sb.AppendLine("END");
        sb.AppendLine("CLOSE dbs;");
        sb.AppendLine("DEALLOCATE dbs;");
        sb.AppendLine("GO");
        return sb.ToString();
    }
}
