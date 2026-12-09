using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using SysLense.Agent.Collectors;
using SysLense.Agent.Events;
using SysLense.Agent.Tests.Support;
using SysLense.Agent.Windows;
using SysLense.Contracts;
using SysLense.Contracts.Payloads;

namespace SysLense.Agent.Tests.Events;

/// <summary>Loads the anonymised event fixture (wevtutil RenderedXml format).</summary>
internal static class EventFixtures
{
    private static readonly XNamespace s_ns = "http://schemas.microsoft.com/win/2004/08/events/event";

    public static List<RawEvent> Load() =>
        XDocument.Load(Path.Combine(AppContext.BaseDirectory, "fixtures", "eventlog", "events.xml")).Root!.Elements(s_ns + "Event").Select(e =>
        {
            var system = e.Element(s_ns + "System")!;
            return new RawEvent(
                system.Element(s_ns + "Channel")!.Value,
                long.Parse(system.Element(s_ns + "EventRecordID")!.Value, CultureInfo.InvariantCulture),
                DateTime.Parse(system.Element(s_ns + "TimeCreated")!.Attribute("SystemTime")!.Value, CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal),
                system.Element(s_ns + "Provider")!.Attribute("Name")!.Value,
                int.Parse(system.Element(s_ns + "EventID")!.Value, CultureInfo.InvariantCulture),
                byte.Parse(system.Element(s_ns + "Level")!.Value, CultureInfo.InvariantCulture),
                e.Element(s_ns + "EventData")?.Elements(s_ns + "Data").Select(d => (string?)d.Value).ToList() ?? [],
                e.Element(s_ns + "RenderingInfo")?.Element(s_ns + "Message")?.Value);
        }).ToList();
}

/// <summary>An event log in memory: honours record ids, channel existence and the page size.</summary>
internal sealed class FakeEventLogSource : IEventLogSource
{
    public Dictionary<string, List<RawEvent>> Channels { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<string> Queries { get; } = [];

    public long LatestRecordId(string channel) =>
        Channels.TryGetValue(channel, out var events) ? events.Select(e => e.RecordId).DefaultIfEmpty(0).Max() : throw new EventLogNotFoundException();

    public IReadOnlyList<RawEvent> Read(string channel, string xpath, int max)
    {
        Queries.Add(channel + ":" + xpath);
        if (!Channels.TryGetValue(channel, out var events))
        {
            throw new EventLogNotFoundException();
        }

        var after = xpath.Contains("EventRecordID > ", StringComparison.Ordinal)
            ? long.Parse(xpath.Split("EventRecordID > ")[1].TakeWhile(char.IsDigit).ToArray(), CultureInfo.InvariantCulture)
            : 0;
        return events.Where(e => e.RecordId > after && EventClassifier.IsCollected(e.Provider, e.EventId, e.Level))
            .OrderBy(e => e.RecordId).Take(max).ToList();
    }
}

public sealed class EventClassifierTests
{
    private static readonly List<RawEvent> s_events = EventFixtures.Load();

    private static RawEvent Fixture(string provider, int id) => s_events.Single(e => e.Provider == provider && e.EventId == id);

    [Theory]
    [InlineData("EventLog", 6008, WindowsEventCategories.UnexpectedShutdown, null)]
    [InlineData("Microsoft-Windows-Kernel-Power", 41, WindowsEventCategories.UnexpectedShutdown, null)]
    [InlineData("User32", 1074, WindowsEventCategories.Shutdown, null)]
    [InlineData("Service Control Manager", 7031, WindowsEventCategories.Service, "ExampleArchiver")]
    [InlineData("Microsoft-Windows-WAS", 5002, WindowsEventCategories.Iis, "WebAppPool")]
    [InlineData("Microsoft-Windows-WAS", 5186, WindowsEventCategories.Iis, "WebAppPool")]
    [InlineData("disk", 153, WindowsEventCategories.Disk, null)]
    [InlineData("Microsoft-Windows-Resource-Exhaustion-Detector", 2004, WindowsEventCategories.Resource, null)]
    [InlineData("Application Error", 1000, WindowsEventCategories.AppCrash, "w3wp.exe")]
    [InlineData(".NET Runtime", 1026, WindowsEventCategories.DotNet, "w3wp.exe")]
    [InlineData("MSSQL$SQLEXPRESS", 17890, WindowsEventCategories.Sql, "SQLEXPRESS")]
    [InlineData("Microsoft-Windows-WindowsUpdateClient", 19, WindowsEventCategories.Change, null)]
    [InlineData("SyncWorker", 0, WindowsEventCategories.Other, null)]
    public void Classifies_ByProviderAndId_NotByMessageText(string provider, int id, string category, string? subject)
    {
        var e = Fixture(provider, id);
        EventClassifier.Category(e.Provider, e.EventId).Should().Be(category);
        EventClassifier.Subject(e.Provider, e.EventId, e.Properties).Should().Be(subject);
    }

    [Theory]
    [InlineData("Ntfs", WindowsEventCategories.Disk)]
    [InlineData("iaStorAC", WindowsEventCategories.Disk)]
    [InlineData("ASP.NET 4.0.30319.0", WindowsEventCategories.DotNet)]
    [InlineData("Microsoft-Windows-IIS-W3SVC-WP", WindowsEventCategories.Iis)]
    [InlineData("SQLAgent$SQLEXPRESS", WindowsEventCategories.Sql)]
    [InlineData("SQLSERVERAGENT", WindowsEventCategories.Sql)]
    [InlineData("Windows Error Reporting", WindowsEventCategories.AppCrash)]
    [InlineData("MsiInstaller", WindowsEventCategories.Change)]
    public void Classifies_OtherKnownProviders(string provider, string category) =>
        EventClassifier.Category(provider, 1).Should().Be(category);

    [Fact]
    public void CollectsErrorsAndWarnings_AndOnlyNotableInformationalEvents()
    {
        EventClassifier.IsCollected("Anything", 1, 2).Should().BeTrue();
        EventClassifier.IsCollected("Anything", 1, 3).Should().BeTrue();
        EventClassifier.IsCollected("Service Control Manager", 7036, 4).Should().BeFalse("service state changes are noise");
        EventClassifier.IsCollected("Service Control Manager", 7045, 4).Should().BeTrue("a new service is a change");
        EventClassifier.IsCollected("User32", 1074, 4).Should().BeTrue();
        EventClassifier.IsCollected("Microsoft-Windows-WAS", 5186, 4).Should().BeTrue();
        EventClassifier.Level(1).Should().Be(WindowsEventLevels.Critical);
        EventClassifier.Level(0).Should().Be(WindowsEventLevels.Information);
    }

    [Fact]
    public void Query_ResumesAfterARecordId_OrBackfillsAWindow()
    {
        var resume = EventClassifier.BuildQuery(4242, TimeSpan.FromHours(24));
        resume.Should().StartWith("*[System[(Level=1 or Level=2 or Level=3 or (Provider[@Name='EventLog'] and (EventID=6005 or EventID=6006 or EventID=6008))")
            .And.EndWith(" and EventRecordID > 4242]]").And.NotContain("timediff");

        EventClassifier.BuildQuery(null, TimeSpan.FromHours(24)).Should().EndWith(" and TimeCreated[timediff(@SystemTime) <= 86400000]]]");
    }
}

public sealed class EventLogCollectorTests
{
    private static readonly DateTime Now = new(2025, 11, 26, 0, 0, 0, DateTimeKind.Utc);
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static (EventLogCollector Collector, FakeBatchStore Store, FakeEventLogSource Source) Create(Action<Configuration.AgentOptions>? configure = null)
    {
        var source = new FakeEventLogSource();
        foreach (var g in EventFixtures.Load().GroupBy(e => e.Channel))
        {
            source.Channels[g.Key] = [.. g];
        }

        var store = new FakeBatchStore();
        return (new EventLogCollector(store, source, TestOptions.Create(configure)), store, source);
    }

    private static List<WindowsEvent> Events(FakeBatchStore store) => store.Batches.Where(b => b.Kind == BatchKinds.WindowsEvents)
        .SelectMany(b => JsonSerializer.Deserialize(b.PayloadJson, ContractsJsonContext.Default.WindowsEventsPayload)!.Events).ToList();

    [Fact]
    public async Task FirstRun_BackfillsBothChannels_ThenResumesAfterTheLastRecord()
    {
        var (collector, store, source) = Create();
        await collector.CollectAsync(new CollectorContext(Now), _ct);

        var events = Events(store);
        events.Should().HaveCount(13, "every fixture event except the service state change (7036)");
        events.Should().NotContain(e => e.EventId == 7036);
        source.Queries.Should().OnlyContain(q => q.Contains("timediff", StringComparison.Ordinal));
        store.State[EventLogCollector.StateKey("System")].Should().Be("1041");
        store.State[EventLogCollector.StateKey("Application")].Should().Be("5020");

        source.Channels["System"].Add(EventFixtures.Load().Single(e => e.EventId == 6008) with { RecordId = 1050, TimestampUtc = Now });
        await collector.CollectAsync(new CollectorContext(Now.AddSeconds(30)), _ct);

        Events(store).Should().HaveCount(14);
        Events(store)[^1].RecordId.Should().Be(1050);
        source.Queries[^2].Should().EndWith("EventRecordID > 1041]]");
        store.State[EventLogCollector.StateKey("System")].Should().Be("1050");
    }

    [Fact]
    public async Task Events_AreClassified_AndRedacted()
    {
        var (collector, store, _) = Create();
        await collector.CollectAsync(new CollectorContext(Now), _ct);

        var events = Events(store);
        var sync = events.Single(e => e.Provider == "SyncWorker");
        sync.Message.Should().Be("Sync failed for user ***: Server=db01;Password=***;");
        sync.Level.Should().Be(WindowsEventLevels.Error);

        var was = events.Single(e => e.EventId == 5002);
        was.Category.Should().Be(WindowsEventCategories.Iis);
        was.Subject.Should().Be("WebAppPool");

        events.Single(e => e.Provider == "MSSQL$SQLEXPRESS").Message.Should().Be("4096", "without a message file the event data is kept");
    }

    [Fact]
    public async Task AFullPage_ResumesAfterItsLastEvent_NotAtTheNewestRecord()
    {
        var (collector, store, _) = Create(o => o.Collectors.EventLog.MaxEventsPerRun = 3);
        await collector.CollectAsync(new CollectorContext(Now), _ct);
        Events(store).Count(e => e.Channel == "System").Should().Be(3);
        store.State[EventLogCollector.StateKey("System")].Should().Be("1009");

        for (var i = 0; i < 4; i++)
        {
            await collector.CollectAsync(new CollectorContext(Now.AddMinutes(i + 1)), _ct);
        }

        Events(store).Select(e => (e.Channel, e.RecordId)).Should().OnlyHaveUniqueItems();
        Events(store).Should().HaveCount(13);
    }

    [Fact]
    public async Task AClearedLog_StartsAgainWithTheBackfillWindow()
    {
        var (collector, store, source) = Create();
        store.State[EventLogCollector.StateKey("System")] = "999999";
        await collector.CollectAsync(new CollectorContext(Now), _ct);

        source.Queries.Single(q => q.StartsWith("System:", StringComparison.Ordinal)).Should().Contain("timediff");
        Events(store).Count(e => e.Channel == "System").Should().Be(9);
        store.State[EventLogCollector.StateKey("System")].Should().Be("1041");
    }

    [Fact]
    public async Task AMissingChannel_IsReportedAsDegraded_AndTheOthersAreStillRead()
    {
        var (collector, store, _) = Create(o =>
        {
            o.Collectors.EventLog.Channels.Add("Application");
            o.Collectors.EventLog.Channels.Add("Microsoft-Windows-Nonexistent/Operational");
        });
        var context = new CollectorContext(Now);
        await collector.CollectAsync(context, _ct);

        context.DegradedMessage.Should().Contain("Microsoft-Windows-Nonexistent/Operational").And.Contain("does not exist");
        Events(store).Should().OnlyContain(e => e.Channel == "Application").And.HaveCount(4);
    }

    [Fact]
    public async Task NothingNew_CommitsNothing()
    {
        var (collector, store, _) = Create();
        await collector.CollectAsync(new CollectorContext(Now), _ct);
        var commits = store.Commits;

        await collector.CollectAsync(new CollectorContext(Now.AddSeconds(30)), _ct);
        store.Commits.Should().Be(commits);
    }
}

public sealed class WindowsEventLogSourceIntegrationTests
{
    [Fact]
    public void ReadsTheSystemLog_ReadOnly()
    {
        var source = new WindowsEventLogSource();
        long latest;
        try
        {
            latest = source.LatestRecordId("System");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or EventLogException)
        {
            Assert.Skip($"System event log not readable here: {ex.Message}");
            return;
        }

        latest.Should().BeGreaterThan(0);
        var events = source.Read("System", EventClassifier.BuildQuery(Math.Max(0, latest - 5000), TimeSpan.FromDays(1)), 20);
        events.Should().OnlyContain(e => e.Channel == "System" && e.RecordId > latest - 5000 && e.TimestampUtc.Kind == DateTimeKind.Utc);
        events.Should().OnlyContain(e => EventClassifier.IsCollected(e.Provider, e.EventId, e.Level));
        events.Select(e => e.RecordId).Should().BeInAscendingOrder();

        var act = () => source.LatestRecordId("SysLense-Nonexistent-Channel");
        act.Should().Throw<EventLogNotFoundException>();
    }
}
