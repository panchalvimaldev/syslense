using SysLense.Contracts.Payloads;
using SysLense.Core.Sql;

namespace SysLense.Core.Tests.Sql;

public class QueryStoreAdviceTests
{
    private static readonly DateTime T = new(2025, 11, 26, 0, 0, 0, DateTimeKind.Utc);

    private static SqlDatabaseInfo Db(int id, string name, string? qs, bool system = false, bool readOnly = false, string state = "ONLINE") =>
        new(id, name, state, "FULL", 130, system, readOnly, false, false, "CHECKSUM", qs, T, []);

    private static SqlConfigPayload Config(int major, params SqlDatabaseInfo[] dbs) =>
        new("SQL1", T, "SRV", $"{major}.0.1", "RTM", null, "Standard", major, T, 4, 1, null, false, false, [], dbs, 4);

    [Fact]
    public void ListsWritableOnlineUserDatabasesWithQueryStoreOff_WithAScript()
    {
        var advice = QueryStoreAdvice.ForInstance(Config(15,
            Db(1, "master", null, system: true), Db(5, "Shop", "OFF"), Db(6, "Sh]op2", "off"), Db(7, "Ok", "READ_WRITE"),
            Db(8, "Archive", "OFF", readOnly: true), Db(9, "Gone", "OFF", state: "OFFLINE")));

        advice!.RuleId.Should().Be("SQL-CFG-001");
        advice.Title.Should().Contain("2 user database(s)");
        advice.Script.Should().Contain("ALTER DATABASE [Shop] SET QUERY_STORE = ON;").And.Contain("[Sh]]op2]")
            .And.NotContain("[Ok]").And.NotContain("Archive").And.NotContain("Gone");
    }

    [Fact]
    public void NoAdvice_WhenAllOn_OrBefore2016()
    {
        QueryStoreAdvice.ForInstance(Config(15, Db(5, "Shop", "READ_WRITE"))).Should().BeNull();
        QueryStoreAdvice.ForInstance(Config(12, Db(5, "Shop", "OFF"))).Should().BeNull();
    }
}

public class IndexComparisonTests
{
    private static readonly DateTime T = new(2025, 11, 26, 0, 0, 0, DateTimeKind.Utc);

    private static SqlIndexInfo Ix(string table, int id, string? name, string keys, string? includes = null, long reads = 0, string type = "NONCLUSTERED") =>
        new("dbo", table, id, name, type, false, false, false, null, keys, includes, 100, 64, reads, 0, 0, 5, null, null);

    private static SqlIndexesPayload Db(string name, params SqlIndexInfo[] indexes) => new("SQL1", name, T, T, indexes, []);

    [Fact]
    public void FindsIndexesMissingInSiblingDatabases_MatchedByDefinitionNotName()
    {
        var diffs = IndexComparison.Compare(
        [
            Db("TenantA", Ix("Orders", 0, null, "", type: "HEAP"), Ix("Orders", 2, "Temp_Test1", "CustomerId", "Total, Date", reads: 9000)),
            Db("TenantB", Ix("Orders", 0, null, "", type: "HEAP"), Ix("Orders", 5, "IX_Cust", "customerid", "date, total", reads: 10)),
            Db("TenantC", Ix("Orders", 0, null, "", type: "HEAP")),
            Db("Other", Ix("Invoices", 2, "IX_X", "A")),
        ]);

        var d = diffs.Should().ContainSingle().Which;
        d.Table.Should().Be("Orders");
        d.PresentIn.Should().Equal("TenantA", "TenantB");
        d.MissingIn.Should().Equal("TenantC");
        d.Names.Should().Equal("Temp_Test1", "IX_Cust");
        d.Reads.Should().Be(9010);
    }

    [Fact]
    public void KeyOrderAndUniquenessMatter_IncludeOrderDoesNot()
    {
        var a = Ix("T", 2, "a", "A, B", "X, Y");
        IndexComparison.Signature(a).Should().Be(IndexComparison.Signature(a with { IncludedColumns = "y, x" }));
        IndexComparison.Signature(a).Should().NotBe(IndexComparison.Signature(a with { KeyColumns = "B, A" }));
        IndexComparison.Signature(a).Should().NotBe(IndexComparison.Signature(a with { IsUnique = true }));
    }
}
