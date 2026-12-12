using System.Diagnostics;
using Microsoft.Data.SqlClient;
using SysLense.Agent.Configuration;
using SysLense.Agent.Sql;

namespace SysLense.Agent.Tests.Sql;

/// <summary>
/// A real SQL Server for integration tests: SYSLENSE_TEST_SQL (any data source managed networking accepts), else the
/// developer's LocalDB (MSSQLLocalDB, through its named pipe). The fixture creates a scratch database with a few
/// tables, indexes and queries, and drops it afterwards; nothing else on the instance is changed. Tests skip when no
/// instance is available.
/// </summary>
public sealed class LocalDbFixture : IAsyncLifetime
{
    public string? Server { get; private set; }

    public string? SkipReason { get; private set; }

    public string Database { get; } = "SysLenseTest_" + Guid.NewGuid().ToString("N")[..12];

    internal SqlInstanceTarget Target => new("TEST", Server!, true, SqlTarget.IsLocalServer(Server!) || Server!.StartsWith(@"np:\\.\", StringComparison.Ordinal),
        new SqlInstanceOptions { Name = "TEST", Server = Server!, IncludeDatabases = { Database } }, null);

    public async ValueTask InitializeAsync()
    {
        SqlTarget.UseManagedNetworking();
        Server = Environment.GetEnvironmentVariable("SYSLENSE_TEST_SQL") ?? await LocalDbPipeAsync().ConfigureAwait(false);
        if (Server is null)
        {
            SkipReason = "No SQL Server for integration tests (set SYSLENSE_TEST_SQL, or install LocalDB).";
            return;
        }

        try
        {
            // Query Store must keep every query: the default since SQL Server 2019 (AUTO) ignores cheap ones.
            // LocalDB and Express create databases with AUTO_CLOSE ON: every unpooled connection would restart the database.
            await ExecAsync("master", $"CREATE DATABASE [{Database}]; ALTER DATABASE [{Database}] SET AUTO_CLOSE OFF;").ConfigureAwait(false);
            await ExecAsync(Database, $"""
                ALTER DATABASE [{Database}] SET QUERY_STORE = ON (OPERATION_MODE = READ_WRITE, INTERVAL_LENGTH_MINUTES = 1, QUERY_CAPTURE_MODE = ALL);
                CREATE TABLE dbo.Orders (Id int IDENTITY PRIMARY KEY, CustomerId int NOT NULL, Note nvarchar(200) NULL, Total money NOT NULL);
                CREATE INDEX IX_Orders_Customer ON dbo.Orders (CustomerId DESC) INCLUDE (Total);
                CREATE TABLE dbo.AuditHeap (Id int NOT NULL, Payload varchar(4000) NULL);
                INSERT dbo.Orders (CustomerId, Note, Total) SELECT TOP (5000) ABS(CHECKSUM(NEWID())) % 100, N'secret note', 9.99 FROM sys.all_objects a CROSS JOIN sys.all_objects b;
                INSERT dbo.AuditHeap (Id, Payload) SELECT TOP (3000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)), 'x' FROM sys.all_objects a CROSS JOIN sys.all_objects b;
                UPDATE dbo.AuditHeap SET Payload = REPLICATE('y', 3000) WHERE Id % 7 = 0;
                """).ConfigureAwait(false);
            for (var i = 0; i < 20; i++)
            {
                await ExecAsync(Database, $"SELECT COUNT(*) FROM dbo.Orders WHERE CustomerId = {i} AND Note = N'customer {i}';").ConfigureAwait(false);
                await ExecAsync(Database, $"SELECT SUM(Total) FROM dbo.Orders o JOIN dbo.AuditHeap h ON h.Id = o.Id WHERE o.CustomerId > {i};").ConfigureAwait(false);
            }

            await ExecAsync(Database, "EXEC sys.sp_query_store_flush_db;").ConfigureAwait(false);
        }
        catch (SqlException ex)
        {
            SkipReason = $"SQL Server {Server} not usable for integration tests: {ex.Message}";
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Server is null)
        {
            return;
        }

        SqlConnection.ClearAllPools();
        try
        {
            await ExecAsync("master", $"IF DB_ID(N'{Database}') IS NOT NULL BEGIN ALTER DATABASE [{Database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{Database}]; END")
                .ConfigureAwait(false);
        }
        catch (SqlException)
        {
            // Best effort.
        }
    }

    public void SkipIfUnavailable()
    {
        if (SkipReason is not null)
        {
            Assert.Skip(SkipReason);
        }
    }

    /// <summary>Runs test set-up SQL (only against the scratch database or to create/drop it).</summary>
    internal async Task ExecAsync(string database, string sql)
    {
        await using var c = await OpenAsync(database).ConfigureAwait(false);
#pragma warning disable CA2100 // Test set-up SQL built from constants and a generated database name.
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 120 };
#pragma warning restore CA2100
        await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    /// <summary>An open, unpooled read-write connection for test set-up (scratch database or master).</summary>
    internal async Task<SqlConnection> OpenAsync(string database)
    {
        var b = new SqlConnectionStringBuilder(SqlTarget.ConnectionString(new SqlInstanceOptions { Name = "TEST", Server = Server! }))
        {
            InitialCatalog = database,
            ApplicationIntent = ApplicationIntent.ReadWrite,
            Pooling = false,
        };
        var c = new SqlConnection(b.ConnectionString);
        await c.OpenAsync().ConfigureAwait(false);
        return c;
    }

    private static async Task<string?> LocalDbPipeAsync()
    {
        if (await RunAsync("start MSSQLLocalDB").ConfigureAwait(false) is null)
        {
            return null;
        }

        var info = await RunAsync("info MSSQLLocalDB").ConfigureAwait(false);
        var line = info?.Split('\n').FirstOrDefault(l => l.Contains("pipe name:", StringComparison.OrdinalIgnoreCase));
        var pipe = line?[(line.IndexOf(':', StringComparison.Ordinal) + 1)..].Trim();
        return string.IsNullOrEmpty(pipe) ? null : pipe;
    }

    private static async Task<string?> RunAsync(string arguments)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("sqllocaldb", arguments)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (p is null)
            {
                return null;
            }

            var output = await p.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
            await p.WaitForExitAsync().ConfigureAwait(false);
            return p.ExitCode == 0 ? output : null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null; // sqllocaldb not installed.
        }
    }
}
