using SysLense.Core.HealthCheck;

namespace SysLense.Core.Tests.HealthCheck;

public sealed class AnonymiserTests
{
    private static Anonymiser Map(params (string Kind, string Name)[] names) => new(names.Select(n => new NamedEntity(n.Kind, n.Name)));

    [Fact]
    public void Names_AreReplacedWholeAndCaseInsensitively_LongestFirst()
    {
        var a = Map((NameKinds.Table, "Orders"), (NameKinds.Table, "OrdersArchive"), (NameKinds.Database, "Shop"));

        a.Apply("shop: dbo.OrdersArchive, IX_Orders_Date, Shopping").Should().Be("database-1: dbo.table-2, IX_table-1_Date, Shopping");
    }

    [Fact]
    public void TheServersOwnName_IsLabelledServer_AlsoWhenSeenAsHostAndInstance() =>
        Map((NameKinds.Host, "SRV9"), (NameKinds.Instance, "SRV9"), (NameKinds.Server, "SRV9")).Apply("on SRV9").Should().Be("on server-1");

    [Fact]
    public void OrdinaryWords_StayReadableInSentences_ButAreHiddenAsIdentifiers()
    {
        var a = Map((NameKinds.Host, "WEB"), (NameKinds.Table, "Users"), (NameKinds.Database, "Reports"));

        a.Apply("the web server; users wait; SELECT * FROM Users u; dbo.Users; [Users]")
            .Should().Be("the web server; users wait; SELECT * FROM table-1 u; dbo.table-1; [table-1]");
        a.Apply("Top query in Reports; the reports are slow").Should().Be("Top query in database-1; the reports are slow");
    }

    [Fact]
    public void TwoLetterNames_AreHiddenInTheirOwnCase() =>
        Map((NameKinds.Database, "HR")).Apply("SQL in HR took 2 hr").Should().Be("SQL in database-1 took 2 hr");

    [Fact]
    public void IpAddresses_GetTheSameLabelEverywhere_TimesAndVersionsStay() =>
        Map().Apply("192.0.2.7 then 2001:db8::1 then 192.0.2.7 at 10:05:30").Should().Be("ip-1 then ip-2 then ip-1 at 10:05:30");

    [Theory]
    [InlineData("SELECT * FROM dbo.Orders o JOIN [sales].[Order Lines] l ON l.OrderId = o.Id", "table:Order Lines,table:Orders")]
    [InlineData("update Archive.dbo.Invoices set X = 1", "database:Archive,table:Invoices")]
    [InlineData("BACKUP DATABASE [TenantC] TO DISK = ?", "database:TenantC")]
    [InlineData("INSERT INTO #tmp SELECT * FROM sys.objects; EXEC dbo.Recalc", "table:Recalc")]
    [InlineData("UPDATE STATISTICS dbo.Orders", "table:Orders")]
    [InlineData(null, "")]
    public void SqlNames_FindsObjects_NotVariablesTempTablesOrSystemObjects(string? sql, string expected) =>
        string.Join(',', SqlNames.Find(sql).Distinct().Select(n => n.Kind + ":" + n.Name).Order(StringComparer.Ordinal)).Should().Be(expected);

    [Fact]
    public void CopyForAi_MasksLiteralsQueryStringsAndPasswords()
    {
        var text = AiSummary.Redact("WHERE Name = N'O''Brien' /login?token=abc123 password=hunter2");

        text.Should().NotContain("Brien").And.NotContain("abc123").And.NotContain("hunter2").And.Contain("/login?…");
    }
}
