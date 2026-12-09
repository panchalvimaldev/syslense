using SysLense.Agent.Iis;
using SysLense.Contracts.Payloads;

namespace SysLense.Agent.Tests.Iis;

public class IisMinuteAggregatorTests
{
    private static readonly DateTime M0 = new(2025, 11, 25, 10, 29, 0, DateTimeKind.Utc);

    private static IisMinuteAggregator Aggregator(IisAggregationLimits? limits = null, IisRedactor? redactor = null) =>
        new(2, limits ?? new IisAggregationLimits(), redactor ?? new IisRedactor([], false, null));

    private static W3CEntry Entry(int second, string stem = "/a", int status = 200, int? time = 100, string client = "198.51.100.7",
        long? sent = 1000, string method = "GET", string? ua = "UA") =>
        new(M0.AddSeconds(second), method, stem, null, null, client, ua, null, status, 0, 0, sent, 200, time);

    [Fact]
    public void SiteTotal_CountsStatusesTimesAndBytes()
    {
        var agg = Aggregator();
        agg.Add(Entry(1, status: 200, time: 100), 0, "f");
        agg.Add(Entry(2, status: 304, time: 200), 10, "f");
        agg.Add(Entry(3, status: 404, time: 300), 20, "f");
        agg.Add(Entry(4, status: 500, time: 400), 30, "f");

        var total = agg.Flush(M0.AddHours(1), TimeSpan.Zero).Requests.Single(r => r.Url is null);

        total.Should().Be(new IisRequestAggregate(2, "", null, M0, 4, 1, 1, 1, 1, 250, 400, 400, 1000, 4000, 800));
    }

    [Fact]
    public void P95_IsNearestRank()
    {
        IisMinuteAggregator.P95(Enumerable.Range(1, 100).ToList()).Should().Be(95);
        IisMinuteAggregator.P95(Enumerable.Range(1, 20).ToList()).Should().Be(19);
        IisMinuteAggregator.P95([7]).Should().Be(7);
        IisMinuteAggregator.P95([]).Should().BeNull();
    }

    [Fact]
    public void Urls_AreNormalised_GroupedByMethod_AndCaseInsensitive()
    {
        var agg = Aggregator();
        agg.Add(Entry(1, "/Order/Details/1"), 0, "f");
        agg.Add(Entry(2, "/order/details/2"), 1, "f");
        agg.Add(Entry(3, "/Order/Details/3", method: "POST"), 2, "f");

        var rows = agg.Flush(M0.AddHours(1), TimeSpan.Zero).Requests.Where(r => r.Url is not null).ToList();

        rows.Should().HaveCount(2);
        rows.Single(r => r.Method == "GET").Should().Match<IisRequestAggregate>(r => r.Url == "/Order/Details/{id}" && r.Count == 2);
    }

    [Fact]
    public void MissingFields_GiveNullsNotZeros()
    {
        var agg = Aggregator();
        agg.Add(Entry(1, time: null, sent: null), 0, "f");

        var total = agg.Flush(M0.AddHours(1), TimeSpan.Zero).Requests[0];
        total.TimeAvgMs.Should().BeNull();
        total.TimeP95Ms.Should().BeNull();
        total.BytesSent.Should().BeNull();
    }

    [Fact]
    public void Minutes_FlushWhenALaterMinuteAppears_OrAfterTheDelay()
    {
        var agg = Aggregator();
        agg.Add(Entry(10), 100, "f1");
        agg.Flush(M0.AddSeconds(30), TimeSpan.FromMinutes(2)).IsEmpty.Should().BeTrue("the minute is still in progress");
        agg.EarliestOpen.Should().Be((100L, "f1"));

        agg.Add(Entry(70), 200, "f2");   // next minute
        var first = agg.Flush(M0.AddSeconds(75), TimeSpan.FromMinutes(2));
        first.Requests.Should().OnlyContain(r => r.MinuteUtc == M0);
        agg.EarliestOpen.Should().Be((200L, "f2"), "the committed position must not skip the open minute");

        agg.Flush(M0.AddMinutes(4), TimeSpan.FromMinutes(2)).Requests.Should().OnlyContain(r => r.MinuteUtc == M0.AddMinutes(1));
        agg.EarliestOpen.Should().BeNull();
        agg.OpenMinutes.Should().Be(0);
    }

    [Fact]
    public void UrlTail_IsFoldedIntoOther_KeepingTheMostExpensive()
    {
        var agg = Aggregator(new IisAggregationLimits(MaxUrlsPerMinute: 2));
        agg.Add(Entry(1, "/cheap1", time: 1), 0, "f");
        agg.Add(Entry(2, "/cheap2", time: 2), 0, "f");
        agg.Add(Entry(3, "/expensive", time: 9000), 0, "f");
        agg.Add(Entry(4, "/medium", time: 500), 0, "f");

        var rows = agg.Flush(M0.AddHours(1), TimeSpan.Zero).Requests.Where(r => r.Url is not null).ToList();

        rows.Select(r => r.Url).Should().Equal("/expensive", "/medium", IisMinuteAggregator.OtherUrl);
        rows[^1].Count.Should().Be(2);
        rows[^1].TimeSumMs.Should().Be(3);
    }

    [Fact]
    public void Clients_ShowTheirTopUrls_404sAndUserAgent()
    {
        var agg = Aggregator();
        for (var i = 0; i < 5; i++)
        {
            agg.Add(Entry(i, "/GetDetail", client: "203.0.113.10", time: 5000), i, "f");
        }

        agg.Add(Entry(10, "/backup.zip", 404, client: "203.0.113.66", ua: null), 10, "f");
        agg.Add(Entry(11, "/.env", 404, client: "203.0.113.66", ua: null), 11, "f");

        var clients = agg.Flush(M0.AddHours(1), TimeSpan.Zero).Clients;

        var storm = clients.Single(c => c.Client == "203.0.113.10");
        storm.Count.Should().Be(5);
        storm.TimeSumMs.Should().Be(25_000);
        storm.TopUrls.Should().Equal(new IisUrlCount("/GetDetail", 5));
        storm.UserAgent.Should().Be("UA");

        var scanner = clients.Single(c => c.Client == "203.0.113.66");
        scanner.Status404.Should().Be(2);
        scanner.DistinctUrls.Should().Be(2);
    }

    [Fact]
    public void Clients_AreCapped_ByCountAndByTime()
    {
        var agg = Aggregator(new IisAggregationLimits(MaxClientsPerMinute: 5));
        for (var i = 0; i < 20; i++)
        {
            for (var n = 0; n <= i; n++)
            {
                agg.Add(Entry(n % 60, client: $"198.51.100.{i}", time: 1), 0, "f");
            }
        }

        agg.Add(Entry(30, client: "192.0.2.1", time: 600_000), 0, "f");   // one huge request

        var clients = agg.Flush(M0.AddHours(1), TimeSpan.Zero).Clients;
        clients.Should().HaveCount(6);
        clients.Should().Contain(c => c.Client == "192.0.2.1", "the most time-consuming client is kept even with few requests");
    }

    [Fact]
    public void Samples_KeepSlowest_All5xx_AndOverThreshold_WithReasons_AndRedaction()
    {
        var redactor = new IisRedactor(["id"], keepUserNames: false, ipSalt: null);
        var agg = Aggregator(new IisAggregationLimits(SlowRequestMs: 1000, SlowestPerMinute: 2), redactor);
        agg.Add(new W3CEntry(M0.AddSeconds(1), "GET", "/fast", "id=1&token=x", "alice", "198.51.100.7", "UA", null, 200, 0, 0, 1, 1, 10), 0, "f");
        agg.Add(new W3CEntry(M0.AddSeconds(2), "POST", "/api/Users/jane@example.com/save", null, null, "198.51.100.7", "UA", null, 500, 0, 0, 1, 1, 20), 0, "f");
        agg.Add(new W3CEntry(M0.AddSeconds(3), "GET", "/slow", "id=7&token=x", "alice", "198.51.100.7", "UA", null, 200, 0, 0, 1, 1, 5000), 0, "f");
        agg.Add(new W3CEntry(M0.AddSeconds(4), "GET", "/medium", null, null, "198.51.100.7", "UA", null, 200, 0, 0, 1, 1, 300), 0, "f");

        var samples = agg.Flush(M0.AddHours(1), TimeSpan.Zero).Samples;

        samples.Select(s => s.UriStem).Should().Equal("/api/Users/{email}/save", "/slow", "/medium");
        samples[0].Reasons.Should().Equal(IisSampleReasons.ServerError);
        samples[1].Reasons.Should().BeEquivalentTo([IisSampleReasons.Slow, IisSampleReasons.Slowest]);
        samples[1].UriQuery.Should().Be("id=7");
        samples[1].UserName.Should().BeNull();
        samples[2].Reasons.Should().Equal(IisSampleReasons.Slowest);
    }

    [Fact]
    public void ErrorSamples_AreCapped()
    {
        var agg = Aggregator(new IisAggregationLimits(MaxErrorSamplesPerMinute: 3, SlowestPerMinute: 0));
        for (var i = 0; i < 10; i++)
        {
            agg.Add(Entry(i, status: 503), 0, "f");
        }

        var result = agg.Flush(M0.AddHours(1), TimeSpan.Zero);
        result.Samples.Should().HaveCount(3);
        result.Requests[0].Status5xx.Should().Be(10, "aggregates still count everything");
    }
}
