using SysLense.Contracts.Payloads;
using SysLense.Core.Timeline;
using SysLense.Core.Toolbox;

namespace SysLense.Core.Tests.Toolbox;

public class StatSummaryTests
{
    [Fact]
    public void Of_GivesAverageNearestRankP95PeakAndLow_IgnoringNonFinite()
    {
        var s = StatSummary.Of([.. Enumerable.Range(1, 100).Select(i => (double)i), double.NaN, double.PositiveInfinity])!;

        s.Should().Be(new StatSummary(50.5, 95, 100, 1, 100));
        StatSummary.Of([]).Should().BeNull();
        StatSummary.Of([7]).Should().Be(new StatSummary(7, 7, 7, 7, 1));
    }

    [Fact]
    public void CheckLimits_ClampTop() =>
        new[] { CheckLimits.Top(new CheckRequest()), CheckLimits.Top(new CheckRequest(Top: 0)), CheckLimits.Top(new CheckRequest(Top: 1000)) }
            .Should().Equal(CheckLimits.DefaultTop, 1, CheckLimits.MaxTop);
}

public class SpikeFinderTests
{
    private static readonly DateTime T0 = new(2025, 11, 25, 9, 0, 0, DateTimeKind.Utc);

    private static List<MinuteValue> Series(params double[] values) => [.. values.Select((v, i) => new MinuteValue(T0.AddMinutes(i), v))];

    [Fact]
    public void WorstPeriods_MergeShortGaps_AndRankByPeakTimesDuration()
    {
        //             0   1   2   3   4   5   6   7   8   9  10  11
        var s = Series(10, 80, 85, 10, 90, 10, 10, 10, 10, 95, 10, 10);

        var periods = SpikeFinder.WorstPeriods(s, threshold: 70, top: 5, maxGapMinutes: 1);

        periods.Should().HaveCount(2);
        periods[0].Should().Be(new SpikePeriod(T0.AddMinutes(1), T0.AddMinutes(5), 4, 90, 85, T0.AddMinutes(4)));
        periods[1].Minutes.Should().Be(1);
        periods[1].Peak.Should().Be(95);
    }

    [Fact]
    public void WorstMinutes_AreHighestFirst() =>
        SpikeFinder.WorstMinutes(Series(1, 5, 3), 2).Select(m => m.Value).Should().Equal(5, 3);

    [Fact]
    public void Drops_FindASharpFall_ReportedOnceAtItsLowestPoint()
    {
        var s = Series(3000, 3100, 3050, 900, 400, 600, 2500, 2600);

        var drops = SpikeFinder.Drops(s, minDropPct: 50, top: 5);

        drops.Should().ContainSingle().Which.Should().Be(new SpikeDrop(T0.AddMinutes(4), 3100, 400, 100.0 * 2700 / 3100));
    }

    [Fact]
    public void Drops_IgnoreSlowDecline() =>
        SpikeFinder.Drops(Series([.. Enumerable.Range(0, 120).Select(i => 3000.0 - (i * 20))]), 50, 5, lookbackMinutes: 30).Should().BeEmpty();
}

public class CoverageTests
{
    [Fact]
    public void Gaps_IncludeTheEdgesOfTheWindow()
    {
        var t0 = new DateTime(2025, 11, 25, 0, 0, 0, DateTimeKind.Utc);
        var minutes = Enumerable.Range(10, 3).Concat(Enumerable.Range(40, 2)).Select(m => t0.AddMinutes(m));

        Coverage.Gaps(minutes, new TimeRange(t0, t0.AddMinutes(60)), TimeSpan.FromMinutes(5)).Should().Equal(
            new DataGap(t0, t0.AddMinutes(10)), new DataGap(t0.AddMinutes(13), t0.AddMinutes(40)), new DataGap(t0.AddMinutes(42), t0.AddMinutes(60)));
    }
}

public class HeuristicTests
{
    [Theory]
    [InlineData("/site.bak", ScannerPaths.Backup)]
    [InlineData("/backup.zip", ScannerPaths.Backup)]
    [InlineData("/db/dump.sql", ScannerPaths.Backup)]
    [InlineData("/www-backup-2024.tar.gz", ScannerPaths.Backup)]
    [InlineData("/.git/config", ScannerPaths.Hidden)]
    [InlineData("/.env", ScannerPaths.Hidden)]
    [InlineData("/web.config", ScannerPaths.Hidden)]
    [InlineData("/wp-admin/install.php", ScannerPaths.Admin)]
    [InlineData("/orders/details", null)]
    [InlineData("/backups/list", null)]
    [InlineData("/css/site.css", null)]
    public void ScannerPaths_ClassifyProbes(string path, string? expected) => ScannerPaths.Classify(path).Should().Be(expected);

    [Theory]
    [InlineData("IX_Temp1", true)]
    [InlineData("tmp_ix_orders", true)]
    [InlineData("_dta_index_Orders_7_123", true)]
    [InlineData("missing_index_42", true)]
    [InlineData("IX_Orders_copy", true)]
    [InlineData("IX_Orders_CustomerId", false)]
    [InlineData("IX_Templates_Name", false)]
    [InlineData("IX_Tests_Name", false)]
    [InlineData("PK_Orders", false)]
    [InlineData(null, false)]
    public void IndexNames_FlagOnlyTemporaryLookingNames(string? name, bool temporary) => IndexNames.LooksTemporary(name).Should().Be(temporary);

    [Fact]
    public void RiskyExtensions_ListWhatIsServed()
    {
        RiskyExtensions.NotFiltered([".bak", ".config"], [], allowUnlisted: true).Should().Contain(".zip").And.NotContain(".bak").And.NotContain(".config");
        RiskyExtensions.NotFiltered([], [".zip", ".html"], allowUnlisted: false).Should().Equal(".zip");
    }

    [Fact]
    public void Overlaps_PairDifferentRuns_LongestFirst()
    {
        var t = new DateTime(2025, 11, 25, 1, 0, 0, DateTimeKind.Utc);
        var runs = new[]
        {
            new TimedRun("Index maintenance", t, t.AddHours(2)),
            new TimedRun("Full backup", t.AddMinutes(30), t.AddHours(1)),
            new TimedRun("Log backup", t.AddMinutes(90), t.AddMinutes(95)),
            new TimedRun("Index maintenance", t.AddMinutes(10), t.AddMinutes(20)),
        };

        var overlaps = Overlaps.Find(runs, TimeSpan.FromMinutes(1), 10);

        overlaps.Select(o => (o.First.Name, o.Second.Name, o.Overlap.TotalMinutes)).Should().Equal(
            ("Index maintenance", "Full backup", 30), ("Index maintenance", "Log backup", 5));
    }
}

public class EndOfSupportTests
{
    private static readonly DateOnly Today = new(2026, 12, 11);

    [Theory]
    [InlineData("Windows Server 2016 Standard", 14393, SupportState.EndingSoon)]
    [InlineData("Windows Server 2012 R2 Datacenter", 9600, SupportState.Ended)]
    [InlineData("Windows Server 2019 Standard", 17763, SupportState.Extended)]
    [InlineData("Windows Server 2022 Standard", 20348, SupportState.Extended)]
    [InlineData("Windows Server 2025 Standard", 26100, SupportState.Mainstream)]
    [InlineData("Windows 11 Pro", 26100, SupportState.Unknown)]
    public void Windows(string product, int build, SupportState state) => EndOfSupport.Windows(product, build, Today).State.Should().Be(state);

    [Fact]
    public void SqlServer()
    {
        EndOfSupport.SqlServer("SQL Server 2016", 13, Today).State.Should().Be(SupportState.Ended);
        var s2019 = EndOfSupport.SqlServer("SQL Server 2019", 15, Today);
        s2019.State.Should().Be(SupportState.Extended);
        s2019.DaysToExtendedEnd.Should().Be(new DateOnly(2030, 1, 8).DayNumber - Today.DayNumber);
        EndOfSupport.SqlServer("SQL Server vNext", 99, Today).State.Should().Be(SupportState.Unknown);
    }
}

public class SqlConfigReviewTests
{
    private static SqlConfigPayload Config(long maxMemory, long maxdop, long cost, int cpus, params SqlDatabaseInfo[] dbs) =>
        new("SQLEXPRESS", DateTime.UtcNow, "SQL01", "16.0", "RTM", null, "Standard Edition", 16, DateTime.UtcNow, cpus, 32L << 20, null, false, false,
            [new("max server memory (MB)", maxMemory, maxMemory), new("max degree of parallelism", maxdop, maxdop), new("cost threshold for parallelism", cost, cost)],
            dbs, 4);

    private static SqlDatabaseInfo Db(string name, bool shrink = false, string pageVerify = "CHECKSUM", int? growthPct = null) =>
        new(5, name, "ONLINE", "FULL", 160, false, false, shrink, false, pageVerify, "READ_WRITE", DateTime.UtcNow,
            [new SqlFileInfo(name, "ROWS", @"D:\data\" + name + ".mdf", 4096, null, growthPct is null ? 256 : null, growthPct)]);

    [Fact]
    public void Defaults_AreFlagged_WithReasons()
    {
        var notes = SqlConfigReview.Review(Config(SqlConfigReview.MaxServerMemoryNotSet, 0, 5, 16, Db("Db1", shrink: true, pageVerify: "NONE", growthPct: 10)));

        notes.Select(n => (n.Database, n.Setting)).Should().Equal(
            (null, "max server memory (MB)"), (null, "max degree of parallelism"), (null, "cost threshold for parallelism"),
            ("Db1", "auto shrink"), ("Db1", "page verify"), ("Db1", "file growth (Db1)"));
    }

    [Fact]
    public void AWellConfiguredServer_HasNoNotes() =>
        SqlConfigReview.Review(Config(26_000, 8, 50, 16, Db("Db1"))).Should().BeEmpty();
}
