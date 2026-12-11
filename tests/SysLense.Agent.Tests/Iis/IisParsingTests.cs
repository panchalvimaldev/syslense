using SysLense.Agent.Iis;
using SysLense.Contracts.Payloads;

namespace SysLense.Agent.Tests.Iis;

internal static class IisFixtures
{
    public static string Root => Path.Combine(AppContext.BaseDirectory, "fixtures", "iis");

    public const string DefaultFields =
        "#Fields: date time s-ip cs-method cs-uri-stem cs-uri-query s-port cs-username c-ip cs(User-Agent) cs(Referer) sc-status sc-substatus sc-win32-status time-taken";

    public const string FullFields =
        "#Fields: date time s-ip cs-method cs-uri-stem cs-uri-query s-port cs-username c-ip cs(User-Agent) cs(Referer) cs-host sc-status sc-substatus sc-win32-status sc-bytes cs-bytes time-taken X-Forwarded-For";

    public static W3CFields Default => W3CFields.TryParse(DefaultFields)!;

    public static W3CFields Full => W3CFields.TryParse(FullFields)!;

    /// <summary>A full-fields line: time "HH:mm:ss" on 2025-11-25.</summary>
    public static string Line(string time, string stem, int status = 200, int timeTaken = 100, string client = "198.51.100.7",
        string method = "GET", long bytes = 1000, string query = "-", string xff = "-") =>
        $"2025-11-25 {time} 10.0.0.5 {method} {stem} {query} 443 - {client} Mozilla/5.0 - app.example.org {status} 0 0 {bytes} 200 {timeTaken} {xff}";
}

public class W3CLogParserTests
{
    [Fact]
    public void Fields_MapsKnownColumns_CaseInsensitively()
    {
        var f = W3CFields.TryParse(IisFixtures.FullFields)!;
        f.Names.Should().HaveCount(19);
        f.IsUsable.Should().BeTrue();
        f.Host.Should().Be(11);
        f.ForwardedFor.Should().Be(18);
        W3CFields.TryParse("#Software: IIS").Should().BeNull();
        W3CFields.TryParse("#fields: DATE TIME CS-URI-STEM SC-STATUS")!.IsUsable.Should().BeTrue();
    }

    [Fact]
    public void Parse_ReadsAFullLine()
    {
        W3CLogParser.TryParse(IisFixtures.Line("10:29:01", "/a/b", 503, 1234, bytes: 6150, query: "x=1"), IisFixtures.Full, out var e).Should().BeTrue();

        e.TimestampUtc.Should().Be(new DateTime(2025, 11, 25, 10, 29, 1, DateTimeKind.Utc));
        e.TimestampUtc.Kind.Should().Be(DateTimeKind.Utc);
        e.Method.Should().Be("GET");
        e.Stem.Should().Be("/a/b");
        e.Query.Should().Be("x=1");
        e.Status.Should().Be(503);
        e.TimeTakenMs.Should().Be(1234);
        e.BytesSent.Should().Be(6150);
        e.BytesReceived.Should().Be(200);
        e.Host.Should().Be("app.example.org");
        e.User.Should().BeNull("'-' means empty");
    }

    [Fact]
    public void Parse_WithoutByteAndHostFields_LeavesThemNull()
    {
        const string line = "2025-11-25 10:29:05 10.0.0.5 GET /x - 443 alice 198.51.100.7 Mozilla/5.0+(Windows+NT) - 200 0 0 140";
        W3CLogParser.TryParse(line, IisFixtures.Default, out var e).Should().BeTrue();

        e.BytesSent.Should().BeNull();
        e.BytesReceived.Should().BeNull();
        e.Host.Should().BeNull();
        e.User.Should().Be("alice");
        e.UserAgent.Should().Be("Mozilla/5.0 (Windows NT)", "W3C encodes spaces as '+'");
    }

    [Fact]
    public void Parse_PrefersTheFirstForwardedForAddress()
    {
        W3CLogParser.TryParse(IisFixtures.Line("11:00:20", "/", client: "10.0.0.1", xff: "192.0.2.44,+10.0.0.1"), IisFixtures.Full, out var e)
            .Should().BeTrue();
        e.ClientIp.Should().Be("192.0.2.44");
    }

    [Theory]
    [InlineData("this is not a log line")]
    [InlineData("2025-11-25 10:29:01 10.0.0.5 GET /x")]                                       // too few columns
    [InlineData("2025-13-45 10:29:01 10.0.0.5 GET /x - 443 - 198.51.100.4 UA - 200 0 0 1")]          // bad date
    [InlineData("2025-11-25 10:29:01 10.0.0.5 GET /x - 443 - 198.51.100.4 UA - OK 0 0 1")]           // bad status
    [InlineData("#Date: 2025-11-25 10:29:00")]
    [InlineData("")]
    public void Parse_RejectsMalformedLines(string line) =>
        W3CLogParser.TryParse(line, IisFixtures.Default, out _).Should().BeFalse();

    [Fact]
    public void Parse_AcceptsFractionalSeconds()
    {
        W3CLogParser.TryParseTimestamp("2025-11-25", "10:29:01.250", out var ts).Should().BeTrue();
        ts.Millisecond.Should().Be(250);
    }
}

public class UrlNormalizerTests
{
    [Theory]
    [InlineData("/Orders/GetInvoicePdf", "/Orders/GetInvoicePdf")]
    [InlineData("/Order/Details/12345", "/Order/Details/{id}")]
    [InlineData("/files/12345.pdf", "/files/{id}.pdf")]
    [InlineData("/doc/3f2504e0-4f89-11d3-9a0c-0305e82c3301/view", "/doc/{guid}/view")]
    [InlineData("/blob/0123456789abcdef0123", "/blob/{hex}")]
    [InlineData("/report/2025-11-25", "/report/{date}")]
    [InlineData("/session/aB3dE5fG7hJ9kL1mN3pQ5rS7tU9", "/session/{token}")]
    [InlineData("/api/Users/jane.doe@example.com/save", "/api/Users/{email}/save")]
    [InlineData("/itemsyncv3", "/itemsyncv3")]
    [InlineData("/v2/items", "/v2/items")]
    [InlineData("/script.js", "/script.js")]
    [InlineData("", "/")]
    public void Normalize(string stem, string expected) => UrlNormalizer.Normalize(stem).Should().Be(expected);

    [Fact]
    public void Normalize_CapsLength() =>
        UrlNormalizer.Normalize(string.Concat(Enumerable.Repeat("/segment", 100))).Length.Should().Be(UrlNormalizer.MaxLength);

    [Fact]
    public void MaskPersonal_KeepsIdsButHidesEmails() =>
        UrlNormalizer.MaskPersonal("/api/Users/jane.doe@example.com/orders/17").Should().Be("/api/Users/{email}/orders/17");
}

public class IisRedactorTests
{
    [Fact]
    public void Query_KeepsOnlyAllowListedKeys()
    {
        var r = new IisRedactor(["id", "page"], keepUserNames: false, ipSalt: null);
        r.Query("id=4711&token=secret&PAGE=2").Should().Be("id=4711&PAGE=2");
        r.Query("token=secret").Should().BeNull();
        new IisRedactor([], false, null).Query("id=1").Should().BeNull("no allow-list means no query strings at all");
    }

    [Fact]
    public void UserNames_AreDroppedByDefault()
    {
        new IisRedactor([], keepUserNames: false, null).UserName("alice").Should().BeNull();
        new IisRedactor([], keepUserNames: true, null).UserName("alice").Should().Be("alice");
    }

    [Fact]
    public void Client_HashesStablyPerSalt_WhenEnabled()
    {
        var a = new IisRedactor([], false, new byte[32]);
        var b = new IisRedactor([], false, Enumerable.Repeat((byte)1, 32).ToArray());

        a.Client("203.0.113.10").Should().StartWith("h:").And.HaveLength(14).And.Be(a.Client("203.0.113.10"));
        a.Client("203.0.113.10").Should().NotBe(b.Client("203.0.113.10"));
        a.Client("203.0.113.10").Should().NotContain("203");
        new IisRedactor([], false, null).Client("203.0.113.10").Should().Be("203.0.113.10");
    }

    [Fact]
    public void UserAgent_IsTruncated() =>
        IisRedactor.UserAgent(new string('x', 1000))!.Length.Should().Be(IisRedactor.MaxUserAgentLength);
}

public class IisConfigReaderTests
{
    private static IReadOnlyList<IisSiteConfig> Fixture() =>
        IisConfigReader.Parse(File.ReadAllText(Path.Combine(IisFixtures.Root, "applicationHost.config")),
            s => s.Replace("%SYSLENSE_LOGROOT%", @"D:\Logs", StringComparison.Ordinal));

    [Fact]
    public void Reads_SitesAndResolvesLogFolders()
    {
        var sites = Fixture();
        sites.Select(s => s.Id).Should().Equal(1, 2, 3, 4, 5);
        sites[0].Name.Should().Be("Default Web Site");
        sites[0].LogDirectory.Should().Be(@"D:\Logs\W3SVC1");
        sites[1].LogDirectory.Should().Be(@"D:\Logs\W3SVC2");
    }

    [Fact]
    public void DefaultFlags_MissBytesAndHost_ButSiteOverridesAddThem()
    {
        var sites = Fixture();
        IisConfigReader.MissingUseful([.. sites[0].ConfiguredFields]).Should().Equal("sc-bytes", "cs-bytes", "cs-host");
        IisConfigReader.MissingUseful([.. sites[1].ConfiguredFields]).Should().BeEmpty();
        sites[1].ConfiguredFields.Should().Contain("X-Forwarded-For", "custom fields are logged too");
    }

    [Fact]
    public void Reads_Bindings_AndRequestFilteringPerSite()
    {
        var sites = Fixture();
        sites[0].Bindings.Should().Equal(new IisBinding("http", "*:80:"));
        sites[1].Bindings.Should().Equal(new IisBinding("https", "*:443:app.example.org"));
        sites[2].Bindings.Should().BeEmpty();

        sites[0].RequestFiltering.Should().BeEquivalentTo(new IisRequestFiltering(true, [".config", ".ldf", ".mdf"], []));
        sites[1].RequestFiltering!.DeniedExtensions.Should().Equal(".bak", ".config", ".ldf");
    }

    [Fact]
    public void UnsupportedSetups_AreExplained_NotCollected()
    {
        var sites = Fixture();
        sites[2].Problem.Should().Contain("format IIS");
        sites[3].Problem.Should().Contain("disabled");
        sites[3].LoggingEnabled.Should().BeFalse();
        sites[4].Problem.Should().Contain("ETW");
        sites.Skip(2).Should().OnlyContain(s => s.LogDirectory == null);
    }

    [Fact]
    public void CentralLogging_IsReportedForEverySite()
    {
        var xml = File.ReadAllText(Path.Combine(IisFixtures.Root, "applicationHost.config"))
            .Replace("centralLogFileMode=\"Site\"", "centralLogFileMode=\"CentralW3C\"", StringComparison.Ordinal);
        IisConfigReader.Parse(xml, s => s).Should().OnlyContain(s => s.Problem!.Contains("central", StringComparison.Ordinal));
    }

    [Fact]
    public void BadOrEmptyConfigs()
    {
        var act = () => IisConfigReader.Parse("<configuration><oops", s => s);
        act.Should().Throw<InvalidDataException>();
        IisConfigReader.Parse("<configuration />", s => s).Should().BeEmpty();
    }

    [Fact]
    public void FlagsToFields_FollowsW3COrder() =>
        IisConfigReader.FlagsToFields("TimeTaken, Date, BytesSent").Should().Equal("date", "sc-bytes", "time-taken");
}
