using System.Data.Common;

namespace SysLense.Server.Storage;

/// <summary>Read access for the toolbox checks (SPEC §5): each check owns its SELECT and maps the rows itself.</summary>
internal sealed partial class DuckDbStore
{
    /// <summary>
    /// Runs one read-only statement (it must start with SELECT or WITH) and maps every row. Parameters are named
    /// <c>$name</c> in the SQL.
    /// </summary>
    public async Task<IReadOnlyList<T>> ReadAsync<T>(string sql, Func<DbDataReader, T> map, CancellationToken cancellationToken,
        params (string Name, object? Value)[] parameters)
    {
        ArgumentNullException.ThrowIfNull(sql);
        ArgumentNullException.ThrowIfNull(map);
        var head = sql.TrimStart();
        if (!head.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) && !head.StartsWith("WITH", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Only SELECT statements can be read.", nameof(sql));
        }

        await using var conn = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = Command(conn, sql, parameters);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var list = new List<T>();
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(map(r));
        }

        return list;
    }
}
