using SysLense.Agent.Cli;
using SysLense.Agent.Configuration;
using SysLense.Agent.Sql;
using SysLense.Agent.Tests.Support;
using SysLense.Contracts;
using SysLense.Core.Sql;

namespace SysLense.Agent.Tests.Sql;

public class WaitStatsTrackerTests
{
    private static readonly DateTime T0 = new(2025, 11, 26, 1, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void FirstSnapshot_IsTheBaseline_ThenDeltasExcludeBenignWaits()
    {
        var t = new WaitStatsTracker();
        t.Update("SQL1", [new("PAGEIOLATCH_SH", 10, 1000, 10), new("LAZYWRITER_SLEEP", 5, 9000, 0)], T0, TimeSpan.FromMinutes(1)).Should().BeNull();

        var p = t.Update("SQL1", [new("PAGEIOLATCH_SH", 15, 1600, 25), new("LAZYWRITER_SLEEP", 9, 99000, 0), new("LCK_M_X", 2, 300, 1)],
            T0.AddMinutes(1), TimeSpan.FromMinutes(1));

        p!.FromUtc.Should().Be(T0);
        p.ToUtc.Should().Be(T0.AddMinutes(1));
        p.Waits.Should().Equal(new SysLense.Contracts.Payloads.SqlWaitDelta("PAGEIOLATCH_SH", 600, 15, 5),
            new SysLense.Contracts.Payloads.SqlWaitDelta("LCK_M_X", 300, 1, 2));
    }

    [Fact]
    public void TooSoon_ReturnsNull_AndKeepsTheBaseline()
    {
        var t = new WaitStatsTracker();
        t.Update("SQL1", [new("CXPACKET", 1, 100, 0)], T0, TimeSpan.FromMinutes(1));
        t.Update("SQL1", [new("CXPACKET", 2, 200, 0)], T0.AddSeconds(15), TimeSpan.FromMinutes(1)).Should().BeNull();

        t.Update("SQL1", [new("CXPACKET", 3, 400, 0)], T0.AddMinutes(1), TimeSpan.FromMinutes(1))!.Waits.Single().WaitMs.Should().Be(300);
    }

    [Fact]
    public void CounterReset_CountsFromZero()
    {
        var t = new WaitStatsTracker();
        t.Update("SQL1", [new("WRITELOG", 100, 50000, 0)], T0, TimeSpan.Zero);

        t.Update("SQL1", [new("WRITELOG", 3, 120, 0)], T0.AddMinutes(1), TimeSpan.Zero)!.Waits.Single().WaitMs.Should().Be(120);
    }
}

public class SqlCounterSamplerTests
{
    private static readonly DateTime T0 = new(2025, 11, 26, 1, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Gauges_AreImmediate_RatesNeedTwoSamples_KbBecomesBytes()
    {
        var s = new SqlCounterSampler();
        CounterRow[] first =
        [
            new("Buffer Manager", "Page life expectancy", "", 3000, 65792),
            new("Memory Manager", "Total Server Memory (KB)", "", 1024, 65792),
            new("SQL Statistics", "Batch Requests/sec", "", 1000, SqlCounterSampler.PerSecondType),
            new("Locks", "Number of Deadlocks/sec", "Database", 50, SqlCounterSampler.PerSecondType),
            new("Locks", "Number of Deadlocks/sec", "_Total", 7, SqlCounterSampler.PerSecondType),
        ];

        var a = s.Sample(first, T0);
        a.Should().Contain((MetricNames.SqlPageLifeExpectancyS, 3000)).And.Contain((MetricNames.SqlTotalServerMemoryBytes, 1024 * 1024));
        a.Should().NotContain(x => x.Metric == MetricNames.SqlBatchRequestsPerSec);

        var b = s.Sample(first.Select(r => r.Counter == "Batch Requests/sec" ? r with { Value = 2500 } : r).ToList(), T0.AddSeconds(15));
        b.Should().Contain((MetricNames.SqlBatchRequestsPerSec, 100)).And.Contain((MetricNames.SqlDeadlocksPerSec, 0));
    }

    [Theory]
    [InlineData("SQLServer:Buffer Manager", "Buffer Manager")]
    [InlineData("MSSQL$SQLEXPRESS:Buffer Manager  ", "Buffer Manager")]
    public void ObjectWithoutPrefix_StripsTheInstancePrefix(string raw, string expected) =>
        SqlCounterSampler.ObjectWithoutPrefix(raw).Should().Be(expected);
}

public class PlanCacheTrackerTests
{
    private static readonly DateTime S0 = new(2025, 11, 26, 2, 0, 0);
    private static readonly DateTime U0 = new(2025, 11, 26, 1, 0, 0, DateTimeKind.Utc);

    private static PlanCacheRow Row(string key, string hash, DateTime created, long execs, long cpuUs, long maxUs = 1000) =>
        new(key, "0x01", 0, -1, hash, "0xP", created, execs, cpuUs, cpuUs * 2, maxUs, execs * 10, 0, 0);

    [Fact]
    public void Deltas_CountGrowth_NewEntriesFully_AndGroupByQueryHash()
    {
        var t = new PlanCacheTracker();
        t.Update([Row("a", "0xQ1", S0.AddHours(-5), 100, 100_000), Row("old", "0xQ3", S0.AddHours(-5), 5, 5000)], S0, U0).Should().BeNull();

        var d = t.Update(
        [
            Row("a", "0xQ1", S0.AddHours(-5), 150, 160_000),          // grew by 50 executions / 60 ms CPU
            Row("b", "0xQ1", S0.AddMinutes(30), 10, 40_000),           // new since the baseline: counted fully
            Row("c", "0xQ2", S0.AddHours(-3), 99, 99_000),            // older than the baseline but unseen: unknown, skipped
            Row("old", "0xQ3", S0.AddHours(-5), 5, 5000),               // no executions: skipped
        ], S0.AddHours(1), U0.AddHours(1))!;

        var q1 = d.Should().ContainSingle().Which;
        q1.QueryHash.Should().Be("0xQ1");
        q1.Executions.Should().Be(60);
        q1.CpuMs.Should().Be(100);
        q1.Representative.Key.Should().Be("a");
        t.PreviousUtc.Should().Be(U0.AddHours(1));
    }

    [Fact]
    public void RecompiledEntry_WithTheSameKey_CountsAsNew()
    {
        var t = new PlanCacheTracker();
        t.Update([Row("a", "0xQ1", S0.AddHours(-5), 100, 100_000)], S0, U0);

        var d = t.Update([Row("a", "0xQ1", S0.AddMinutes(10), 3, 3000)], S0.AddHours(1), U0.AddHours(1))!;

        d.Single().Executions.Should().Be(3);
    }

    [Fact]
    public void Top_IsTheUnionOfEachRanking()
    {
        PlanCacheDelta D(string h, double cpu, long execs) => new(h, null, Row(h, h, S0, execs, 1), execs, cpu, cpu, cpu, 0, 0, 0);
        var all = new[] { D("cpu", 1000, 1), D("busy", 1, 1000), D("none", 2, 2) };

        PlanCacheTracker.Top(all, 1).Select(d => d.QueryHash).Should().BeEquivalentTo("cpu", "busy");
    }
}

public class SqlAgentFormatTests
{
    [Fact]
    public void AgentDates_AndDurations()
    {
        SqlAgentFormat.AgentDateTime(20251126, 13502).Should().Be(new DateTime(2025, 11, 26, 1, 35, 2));
        SqlAgentFormat.AgentDateTime(0, 0).Should().BeNull();
        SqlAgentFormat.AgentDateTime(20251399, 0).Should().BeNull();
        SqlAgentFormat.DurationSeconds(1_020_304).Should().Be(102 * 3600 + 3 * 60 + 4);
        SqlAgentFormat.RunStatus(0).Should().Be("Failed");
        SqlAgentFormat.StepAction(4, 3).Should().Be("Go to step 3");
    }

    [Theory]
    [InlineData(4, 1, 1, 0, 0, 1, 40000, 235959, "Daily at 04:00")]
    [InlineData(8, 0b1001, 4, 15, 0, 1, 80000, 180000, "Weekly on Sun, Wed every 15 minutes between 08:00 and 18:00")]
    [InlineData(16, 1, 1, 0, 0, 1, 230000, 235959, "Monthly on day 1 at 23:00")]
    [InlineData(32, 6, 1, 0, 16, 1, 10000, 235959, "Monthly on the last Friday at 01:00")]
    [InlineData(64, 0, 0, 0, 0, 0, 0, 0, "When SQL Server Agent starts")]
    public void Schedules_AreReadable(int type, int interval, int subType, int subInterval, int relative, int factor, int start, int end, string expected) =>
        SqlAgentFormat.ScheduleDescription(type, interval, subType, subInterval, relative, factor, 20250101, start, end).Should().Be(expected);

    [Theory]
    [InlineData("sqlcmd -S . -U sa -P Secr3t! -Q \"x\"", "Secr3t!")]
    [InlineData("Server=.;User Id=app;Password=Secr3t!;", "Secr3t!")]
    [InlineData("CREATE LOGIN x WITH PASSWORD = N'Secr3t!'", "Secr3t!")]
    [InlineData("CREATE CREDENTIAL c WITH IDENTITY = 'u', SECRET = 'Secr3t!'", "Secr3t!")]
    public void MaskSecrets_RemovesPasswords(string command, string secret) =>
        SqlAgentFormat.MaskSecrets(command).Should().NotContain(secret).And.Contain("***");
}

public class SqlTargetTests
{
    [Fact]
    public void Discovery_PrefersTcp_ThenNamedPipes_ElseExplainsTheProblem()
    {
        RegistrySqlDiscovery.FromProtocols("MSSQLSERVER", new(true, "1433", null, true, null)).Server.Should().Be("tcp:127.0.0.1,1433");
        RegistrySqlDiscovery.FromProtocols("SQLEXPRESS", new(true, "", "49702", false, null)).Server.Should().Be("tcp:127.0.0.1,49702");
        RegistrySqlDiscovery.FromProtocols("SQLEXPRESS", new(false, null, null, true, "")).Server.Should().Be(@"np:\\.\pipe\MSSQL$SQLEXPRESS\sql\query");
        RegistrySqlDiscovery.FromProtocols("MSSQLSERVER", new(false, null, null, true, null)).Server.Should().Be(@"np:\\.\pipe\sql\query");

        var none = RegistrySqlDiscovery.FromProtocols("SQLEXPRESS", new(false, null, null, false, null));
        none.Server.Should().BeNull();
        none.Problem.Should().Contain("shared memory");
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("lpc:.", false)]
    [InlineData("(localdb)\\MSSQLLocalDB", false)]
    [InlineData("tcp:sql01,1433", true)]
    [InlineData("sql01\\INST", true)]
    [InlineData(@"np:\\.\pipe\sql\query", true)]
    public void Validate_RejectsWhatManagedNetworkingCannotUse(string? server, bool ok) =>
        (SqlTarget.Validate(server) is null).Should().Be(ok);

    [Fact]
    public void Resolve_ConfiguredWinOverDiscovered_DisabledAreSkipped()
    {
        var o = new SqlCollectorOptions();
        o.Instances.Add(new SqlInstanceOptions { Name = "SQLEXPRESS", Server = "tcp:127.0.0.1,1500" });
        o.Instances.Add(new SqlInstanceOptions { Name = "OFF", Server = "tcp:x,1", Enabled = false });
        var discovery = new FakeDiscovery(new("SQLEXPRESS", "np:x", null), new("OFF", "np:y", null), new("OTHER", null, "Only shared memory"));

        var targets = SqlTarget.Resolve(o, discovery);

        targets.Select(t => (t.Name, t.Server, t.Configured)).Should().Equal(("SQLEXPRESS", "tcp:127.0.0.1,1500", true), ("OTHER", "", false));
        targets[1].Problem.Should().Be("Only shared memory");
    }

    [Theory]
    [InlineData(@"np:\\.\pipe\LOCALDB#1A2B\tsql\query", @"\\.\pipe\LOCALDB#1A2B\tsql\query")]
    [InlineData(@" \\.\pipe\sql\query ", @"\\.\pipe\sql\query")]
    [InlineData("tcp:sql01,1433", "tcp:sql01,1433")]
    public void DataSource_DropsTheNamedPipePrefix_WhichManagedNetworkingMisparses(string server, string expected) =>
        SqlTarget.DataSource(server).Should().Be(expected);

    [Theory]
    [InlineData(@"\\.\pipe\x", true)]
    [InlineData("tcp:127.0.0.1,1433", true)]
    [InlineData(@".\SQLEXPRESS", true)]
    [InlineData(@"np:\\.\pipe\x", true)]
    [InlineData("tcp:sql01.example.com,1433", false)]
    public void IsLocalServer(string server, bool local) => SqlTarget.IsLocalServer(server).Should().Be(local);

    [Fact]
    public void ConnectionString_IsReadOnlyIntent_AndPasswordsRoundTripThroughDpapi()
    {
        var protectedPw = SqlTarget.ProtectPassword("pw;x");
        protectedPw.Should().NotContain(";", "base64 never contains the password's separator");
        SqlTarget.UnprotectPassword(protectedPw).Should().Be("pw;x");
        var cs = SqlTarget.ConnectionString(new SqlInstanceOptions { Name = "a", Server = "tcp:h,1", Authentication = "Sql", UserName = "u", PasswordProtected = protectedPw });

        cs.Should().Contain("Application Intent=ReadOnly").And.Contain("Application Name=\"SysLense Agent\"").And.Contain("pw;x");
        SqlTarget.ConnectionString(new SqlInstanceOptions { Name = "a", Server = "tcp:h,1" }).Should().Contain("Integrated Security=True");
    }

    internal sealed class FakeDiscovery(params DiscoveredInstance[] found) : ISqlDiscovery
    {
        public IReadOnlyList<DiscoveredInstance> Discover() => found;
    }
}

public class SqlMappingTests
{
    private static RawRequest Req(int id, int? blockedBy, string? text = "SELECT * FROM t WHERE id = 5") =>
        new(id, "Shop", "suspended", "SELECT", "LCK_M_S", 100, blockedBy, 1, 2000, 3, 0, 1, null, "0xAB", text, null, "web01", "app", "login", 1);

    [Fact]
    public void Samples_MarkHeadBlockers_AndRedactText()
    {
        var now = new DateTime(2025, 11, 26, 1, 0, 0, DateTimeKind.Utc);
        var s = SqlMapping.ToSamples([Req(51, 52), Req(52, 53), Req(53, null), Req(54, null)], now);

        s.Single(x => x.SessionId == 53).IsHeadBlocker.Should().BeTrue();
        s.Where(x => x.SessionId != 53).Should().OnlyContain(x => !x.IsHeadBlocker);
        s[0].StatementText.Should().Be("SELECT * FROM t WHERE id = ?");
        s[0].TextHash.Should().HaveLength(16);
        s[0].TimestampUtc.Should().Be(now);
    }

    [Fact]
    public void QueryStore_KeepsTopByEachMeasure_WithRedactedText()
    {
        QueryStoreRow R(string h, double cpu, long execs) => new(h, null, 1, "SELECT 1 WHERE x = 'a'", null, execs, cpu, cpu, cpu, 0, 0, 0);

        var q = SqlMapping.FromQueryStore("Shop", [R("a", 100, 1), R("b", 1, 100), R("c", 2, 2)], 1);

        q.Select(x => x.QueryHash).Should().Equal("a", "b");
        q[0].Database.Should().Be("Shop");
        q[0].Text.Should().Be("SELECT ? WHERE x = '?'");
    }

    [Fact]
    public void IncludeDatabase_AppliesSystemIncludeAndExcludeLists()
    {
        var shop = new SqlDatabaseRef(5, "Shop", false, true);
        var msdb = new SqlDatabaseRef(4, "msdb", true, false);

        SqlMapping.IncludeDatabase(shop, [], [], false).Should().BeTrue();
        SqlMapping.IncludeDatabase(msdb, [], [], false).Should().BeFalse();
        SqlMapping.IncludeDatabase(msdb, [], [], true).Should().BeTrue();
        SqlMapping.IncludeDatabase(shop, [], ["shop"], false).Should().BeFalse();
        SqlMapping.IncludeDatabase(shop, ["Other"], [], false).Should().BeFalse();
    }

    [Fact]
    public void SetupScript_GrantsReadOnlyPermissions_AndEscapesTheLogin()
    {
        var script = SqlSetupScript.Generate(SqlSetupScript.ServiceLogin, false);

        script.Should().Contain(@"CREATE LOGIN [NT SERVICE\SysLenseAgent] FROM WINDOWS")
            .And.Contain("GRANT VIEW SERVER STATE").And.Contain("GRANT VIEW ANY DEFINITION").And.Contain("GRANT VIEW DATABASE STATE")
            .And.Contain("GRANT SELECT ON dbo.backupset").And.Contain("IF OBJECT_ID(N'dbo.CommandLog', N'U') IS NOT NULL")
            .And.Contain("GRANT SELECT ON dbo.CommandLog");
        script.Should().NotContainAny("sysadmin TO", "ALTER ", "CONTROL", "db_owner", "db_datawriter", "INSERT", "UPDATE", "DELETE");

        var odd = SqlSetupScript.Generate("o'b]x", true);
        odd.Should().Contain("[o'b]]x]").And.Contain("N'o''b]x'").And.Contain("WITH PASSWORD = N'<choose a strong password>'");
    }
}

public class SqlCliTests
{
    private static ParsedCommand Parse(params string[] args)
    {
        CommandLine.TryParse(args, out var cmd, out var error).Should().BeTrue(error);
        return cmd!;
    }

    [Fact]
    public void AddListRemove_EditTheConfigFile_AndProtectThePassword()
    {
        using var dir = new TempDirectory();
        var path = dir.File("agent.json");
        File.WriteAllText(path, """{ "SysLense": { "Api": { "Port": 7444 } } }""");
        var output = new StringWriter();

        SqlCli.Add(Parse("sql-add", "--name", "sql01", "--server", "tcp:sql01.example.com,1433", "--auth", "sql", "--user", "reader",
            "--password-stdin", "--encrypt", "mandatory"), path, new StringReader("Secr3t!\n"), output).Should().Be(0, output.ToString());
        SqlCli.Add(Parse("sql-add", "--name", "local", "--server", @"np:\\.\pipe\sql\query"), path, TextReader.Null, output).Should().Be(0);

        var text = File.ReadAllText(path);
        text.Should().Contain("\"Port\": 7444").And.Contain("PasswordProtected").And.NotContain("Secr3t!");
        var options = SqlCli.LoadOptions(path);
        options.Collectors.Sql.Instances.Select(i => i.Name).Should().Equal("sql01", "local");
        var sql01 = options.Collectors.Sql.Instances[0];
        (sql01.Authentication, sql01.Encrypt, sql01.UserName).Should().Be(("Sql", "Mandatory", "reader"));
        SqlTarget.UnprotectPassword(sql01.PasswordProtected!).Should().Be("Secr3t!");
        AgentOptionsValidator.Validate(options).Should().BeEmpty();

        var list = new StringWriter();
        SqlCli.List(options, new SqlTargetTests.FakeDiscovery(), list);
        list.ToString().Should().Contain("sql01").And.Contain("configured");

        SqlCli.Remove(Parse("sql-remove", "--name", "SQL01"), path, output).Should().Be(0);
        SqlCli.LoadOptions(path).Collectors.Sql.Instances.Select(i => i.Name).Should().Equal("local");
        SqlCli.Remove(Parse("sql-remove", "--name", "nope"), path, output).Should().Be(1);
    }

    [Fact]
    public void Add_RejectsSharedMemoryAndMissingPasswords()
    {
        using var dir = new TempDirectory();
        var output = new StringWriter();

        SqlCli.Add(Parse("sql-add", "--name", "x", "--server", "lpc:."), dir.File("a.json"), TextReader.Null, output).Should().Be(2);
        SqlCli.Add(Parse("sql-add", "--name", "x", "--server", "tcp:h,1", "--auth", "sql", "--user", "u"), dir.File("a.json"), TextReader.Null, output)
            .Should().Be(2);
        File.Exists(dir.File("a.json")).Should().BeFalse();
    }

    [Fact]
    public void Setup_PrintsTheScript()
    {
        var output = new StringWriter();
        SqlCli.Setup(Parse("sql-setup"), output).Should().Be(0);
        output.ToString().Should().Contain(@"[NT SERVICE\SysLenseAgent]");
    }

    [Fact]
    public void Install_GivesTheServiceItsOwnSid() =>
        SystemCommands.ServiceSidUnrestricted(ServiceDefinition.Agent).Arguments.Should().Equal("sidtype", "SysLenseAgent", "unrestricted");
}
