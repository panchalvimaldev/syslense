using SysLense.Agent.Sql;
using SysLense.Agent.Tests.Support;

namespace SysLense.Agent.Tests.Sql;

public class SqlTextRedactorTests
{
    [Theory]
    [InlineData("SELECT * FROM dbo.Orders WHERE CustomerId = 42", "SELECT * FROM dbo.Orders WHERE CustomerId = ?")]
    [InlineData("SELECT name FROM t WHERE email = N'a@example.com'", "SELECT name FROM t WHERE email = '?'")]
    [InlineData("UPDATE t SET note = 'it''s secret' WHERE id = 7", "UPDATE t SET note = '?' WHERE id = ?")]
    [InlineData("SELECT 0x1F2E, 1.5e3, $12.50", "SELECT ?, ?, ?")]
    [InlineData("SELECT a -- the password is hunter2\nFROM t", "SELECT a FROM t")]
    [InlineData("SELECT /* outer /* nested */ still comment */ a FROM t", "SELECT a FROM t")]
    public void Redact_ReplacesLiteralsAndRemovesComments(string sql, string expected) =>
        SqlTextRedactor.Redact(sql).Should().Be(expected);

    [Fact]
    public void Redact_KeepsIdentifiersVariablesAndTempTables()
    {
        var r = SqlTextRedactor.Redact("SELECT [Order 2024], \"Col1\", t2.x FROM #tmp1 t2 WHERE t2.id = @p1 AND Table3.y = 5");

        r.Should().Contain("[Order 2024]").And.Contain("\"Col1\"").And.Contain("t2.x").And.Contain("#tmp1").And.Contain("@p1")
            .And.Contain("Table3.y = ?");
    }

    [Fact]
    public void Redact_CollapsesWhitespace_AndTruncates()
    {
        SqlTextRedactor.Redact("SELECT\r\n\t a ,\n  b   FROM   t").Should().NotContain("\n").And.NotContain("  ");
        SqlTextRedactor.Redact(new string('x', 5000), 100)!.Length.Should().BeLessThanOrEqualTo(100);
    }

    [Fact]
    public void Redact_HandlesUnterminatedLiterals() =>
        SqlTextRedactor.Redact("SELECT 'never closed").Should().Be("SELECT '?'");

    [Fact]
    public void Hash_GroupsVariantsThatDifferOnlyInLiterals()
    {
        var a = SqlTextRedactor.Hash(SqlTextRedactor.Redact("SELECT * FROM t WHERE id = 1"));
        var b = SqlTextRedactor.Hash(SqlTextRedactor.Redact("SELECT * FROM t WHERE id = 2"));
        var c = SqlTextRedactor.Hash(SqlTextRedactor.Redact("SELECT * FROM u WHERE id = 2"));

        a.Should().HaveLength(16).And.Be(b).And.NotBe(c);
        SqlTextRedactor.Hash(null).Should().BeNull();
    }
}

public class SqlErrorLogTests
{
    private const string Log = """
        2025-11-26 01:00:00.10 Server      Microsoft SQL Server 2019 (RTM) - 15.0.2000.5 (X64)
        2025-11-26 01:00:00.12 Server      SQL Server is starting at normal priority base (=7). This is an informational message only.
        2025-11-26 01:05:00.33 Logon       Error: 18456, Severity: 14, State: 8.
        2025-11-26 01:05:00.33 Logon       Login failed for user 'contoso\jdoe'. Reason: Password did not match that for the login provided. [CLIENT: 192.0.2.15]
        2025-11-26 01:06:00.00 spid52      Error: 1105, Severity: 17, State: 2.
        2025-11-26 01:06:00.00 spid52      Could not allocate space for object 'dbo.Orders' in database 'Shop' because the 'PRIMARY' filegroup is full.
        2025-11-26 01:07:00.00 spid9s      SQL Server has encountered 3 occurrence(s) of I/O requests taking longer than 15 seconds to complete on file [D:\Data\Shop.mdf] in database [Shop] (5).
        2025-11-26 01:08:00.00 spid20s     deadlock-list
        2025-11-26 01:08:00.00 spid20s      deadlock victim=process1a2b
        2025-11-26 01:08:00.00 spid20s       inputbuf
        2025-11-26 01:08:00.00 spid20s     UPDATE dbo.Accounts SET Balance = 100 WHERE Id = 5
        2025-11-26 01:09:00.00 spid60      Error: 50000, Severity: 10, State: 1.
        2025-11-26 01:09:00.00 spid60      Informational message from a procedure.
        2025-11-26 01:10:00.00 spid7s      A significant part of sql server process memory has been paged out. This may result in a performance degradation.
        2025-11-26 01:11:00.00 Backup      Database backed up. Database: Shop, creation date(time): 2025/01/01(00:00:00).
        continuation line of the backup message
        """;

    private static readonly Func<DateTime, DateTime> Utc = t => DateTime.SpecifyKind(t.AddHours(-1), DateTimeKind.Utc);

    [Fact]
    public void ParseLines_JoinsContinuationLines()
    {
        var lines = SqlErrorLogParser.ParseLines(Log);

        lines[^1].Text.Should().EndWith("continuation line of the backup message");
        lines[0].Source.Should().Be("Server");
        lines[0].Local.Should().Be(new DateTime(2025, 11, 26, 1, 0, 0, 100));
    }

    [Fact]
    public void Classify_KeepsOnlyUsefulEntries_WithCategories()
    {
        var entries = SqlErrorLogParser.Classify(SqlErrorLogParser.ParseLines(Log), Utc);

        entries.Select(e => e.Category).Should().Equal("restart", "login_failed", "error", "io", "deadlock", "memory");
        var error = entries.Single(e => e.Category == "error");
        error.ErrorNumber.Should().Be(1105);
        error.Severity.Should().Be(17);
        error.Text.Should().StartWith("Could not allocate space");
        error.TimestampUtc.Should().Be(new DateTime(2025, 11, 26, 0, 6, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void Classify_FailedLogins_DropUserNamesAndClientAddresses()
    {
        var entry = SqlErrorLogParser.Classify(SqlErrorLogParser.ParseLines(Log), Utc).Single(e => e.Category == "login_failed");

        entry.Text.Should().Be("Login failed. Reason: Password did not match that for the login provided.");
        entry.Text.Should().NotContain("jdoe").And.NotContain("192.0.2.15");
        entry.ErrorNumber.Should().Be(18456);
    }

    [Fact]
    public void Classify_DeadlockGraph_IsOneEntry_WithoutStatementText()
    {
        var entry = SqlErrorLogParser.Classify(SqlErrorLogParser.ParseLines(Log), Utc).Single(e => e.Category == "deadlock");

        entry.Text.Should().NotContain("Balance");
    }

    [Fact]
    public void Tail_ReadsUtf16_Incrementally_AndFollowsCycling()
    {
        using var dir = new TempDirectory();
        var path = dir.File("ERRORLOG");
        File.WriteAllText(path, "2025-11-26 01:00:00.00 Server      SQL Server is starting at normal priority base (=7).\r\n2025-11-26 01:00:01.00 spid5", System.Text.Encoding.Unicode);

        var (first, state) = SqlErrorLogTail.Read(path, null);
        first.Should().ContainSingle(); // The incomplete second line waits.

        File.AppendAllText(path, "s      second line\r\n", System.Text.Encoding.Unicode);
        var (second, state2) = SqlErrorLogTail.Read(path, state);
        second.Should().ContainSingle().Which.Text.Should().Be("second line");

        var (none, state3) = SqlErrorLogTail.Read(path, state2);
        none.Should().BeEmpty();

        // Cycle: ERRORLOG -> ERRORLOG.1 (with one more line), new ERRORLOG.
        File.AppendAllText(path, "2025-11-26 01:00:02.00 spid5s      last line of old log\r\n", System.Text.Encoding.Unicode);
        File.Move(path, path + ".1");
        File.WriteAllText(path, "2025-11-26 02:00:00.00 Server      first line of new log\r\n", System.Text.Encoding.Unicode);
        File.SetCreationTimeUtc(path, DateTime.UtcNow.AddMinutes(5));

        var (cycled, state4) = SqlErrorLogTail.Read(path, state3);
        cycled.Select(l => l.Text).Should().Equal("last line of old log", "first line of new log");
        state4.Position.Should().Be(new FileInfo(path).Length);
    }
}
