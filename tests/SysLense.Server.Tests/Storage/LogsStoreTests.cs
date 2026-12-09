using SysLense.Contracts;
using SysLense.Contracts.Api;
using SysLense.Contracts.Payloads;
using SysLense.Core.Logs;
using SysLense.Core.Timeline;
using SysLense.Server.Storage;
using SysLense.Server.Tests.Support;
using static SysLense.Server.Tests.Support.TestData;

namespace SysLense.Server.Tests.Storage;

/// <summary>Event log, custom log and scheduled task batches through ingest into DuckDB and back out.</summary>
public sealed class LogsStoreTests : IDisposable
{
    private const string AgentId = "0123456789abcdef0123456789abcdef";
    internal static readonly DateTime T0 = new(2025, 11, 25, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TimeRange Window = new(T0.AddHours(-2), T0.AddHours(2));
    private readonly TempDirectory _dir = new();
    private readonly DuckDbStore _store;
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    public LogsStoreTests() => _store = Store(_dir);

    public void Dispose()
    {
        _store.Dispose();
        _dir.Dispose();
    }

    internal static WindowsEvent Event(DateTime t, long record, string category, string level = WindowsEventLevels.Error, string channel = "System") =>
        new(t, channel, record, "Provider", 1, level, category, "subject", "message " + record);

    /// <summary>One batch of every log kind.</summary>
    internal static BatchItem[] AllKinds(DateTime t0) =>
    [
        Item(1, BatchKinds.WindowsEvents, new WindowsEventsPayload(
        [
            Event(t0.AddMinutes(-30), 100, WindowsEventCategories.UnexpectedShutdown, WindowsEventLevels.Critical),
            Event(t0.AddMinutes(-20), 101, WindowsEventCategories.Service),
            Event(t0.AddMinutes(-10), 102, WindowsEventCategories.Service, WindowsEventLevels.Warning),
            Event(t0.AddMinutes(-5), 5000, WindowsEventCategories.AppCrash, channel: "Application"),
        ]), ContractsJsonContext.Default.WindowsEventsPayload),
        // The same event again (re-read after an agent restart): shown and counted once.
        Item(2, BatchKinds.WindowsEvents, new WindowsEventsPayload([Event(t0.AddMinutes(-20), 101, WindowsEventCategories.Service)]),
            ContractsJsonContext.Default.WindowsEventsPayload),
        Item(3, BatchKinds.AppLogEntries, new AppLogEntriesPayload(
        [
            new("Backup", t0.AddMinutes(-41), "Information", "Starting backup of database Shop", "backup:start", "Shop", null, null, null,
                new Dictionary<string, string> { ["job"] = "Shop" }, "backup.log", 1),
            new("Backup", t0.AddMinutes(-40), "Information", "Backup of database Shop completed", "backup:end", "Shop", 60_000, 1 << 30, null,
                new Dictionary<string, string> { ["thread"] = "Worker-1", ["job"] = "Shop" }, "backup.log", 1),
            new("Backup", t0.AddMinutes(-15), "Error", "Upload failed\n   at X", "upload:failed", "Shop.7z", null, null, null,
                new Dictionary<string, string> { ["job"] = "Shop.7z" }, "backup.log", 2),
            new("Web", t0.AddMinutes(-14), "Error", "Unhandled exception", null, null, null, null, null, null, "web.log", 12),
        ]), ContractsJsonContext.Default.AppLogEntriesPayload),
        Item(4, BatchKinds.AppLogMinutes, new AppLogMinutesPayload(
        [
            new("Backup", t0.AddMinutes(-15), 3, 0, 1, 0),
            new("Web", t0.AddMinutes(-14), 10, 2, 1, 4),
        ]), ContractsJsonContext.Default.AppLogMinutesPayload),
        // The rest of a minute that was sent half-way through: rows are summed.
        Item(5, BatchKinds.AppLogMinutes, new AppLogMinutesPayload([new("Web", t0.AddMinutes(-14), 5, 0, 2, 0)]),
            ContractsJsonContext.Default.AppLogMinutesPayload),
        Item(6, BatchKinds.AppLogSources, new AppLogSourcesPayload(t0,
            [new("Backup", @"D:\Logs", "*.log", "regex", "Generic", 2, 2, t0, 0, 100, 0, null)]), ContractsJsonContext.Default.AppLogSourcesPayload),
        Item(7, BatchKinds.ScheduledTasks, new ScheduledTasksPayload(t0,
            [new(@"\Backups\Nightly", true, "Ready", null, "SYSTEM", ["backup.exe"], ["Daily at 04:00"], t0.AddHours(-8), 1, "Exit code 1", t0.AddHours(16), 0, null)],
            null), ContractsJsonContext.Default.ScheduledTasksPayload),
        Item(8, BatchKinds.ScheduledTaskRuns, new ScheduledTaskRunsPayload(
        [
            new(@"\Backups\Nightly", t0.AddMinutes(-50), t0.AddMinutes(-3), 1, "Exit code 1"),
            new(@"\Other", t0.AddMinutes(-7), null, 0, "Success"),
        ]), ContractsJsonContext.Default.ScheduledTaskRunsPayload),
    ];

    [Fact]
    public async Task EveryLogKind_IsIngested()
    {
        var items = AllKinds(T0);
        var result = await _store.IngestPageAsync(AgentId, Page(items), T0, _ct);

        result.Ingested.Should().Be(items.Length);
        result.Unknown.Should().Be(0);
        result.Invalid.Should().Be(0);
    }

    [Fact]
    public async Task Queries_AnswerTheEventsPage()
    {
        await _store.IngestPageAsync(AgentId, Page(AllKinds(T0)), T0, _ct);

        var events = await _store.GetWindowsEventsAsync(AgentId, Window, null, false, 100, _ct);
        events.Select(e => e.RecordId).Should().Equal(5000, 102, 101, 100);
        (await _store.GetWindowsEventsAsync(AgentId, Window, WindowsEventCategories.Service, true, 100, _ct)).Select(e => e.RecordId).Should().Equal(101);
        var counts = await _store.GetWindowsEventCountsAsync(AgentId, Window, _ct);
        counts[0].Should().Be(new WindowsEventCount(WindowsEventCategories.UnexpectedShutdown, WindowsEventLevels.Critical, 1, T0.AddMinutes(-30)));
        counts.Single(c => c.Category == WindowsEventCategories.Service && c.Level == WindowsEventLevels.Error).Count.Should().Be(1);
        (await _store.GetWindowsErrorCountsAsync(AgentId, Window, _ct)).Sum(c => c.Count).Should().Be(3);

        var totals = await _store.GetAppLogTotalsAsync(AgentId, Window, _ct);
        totals.Should().Equal(new AppLogTotals("Backup", 3, 0, 1, 0), new AppLogTotals("Web", 15, 2, 3, 4));
        (await _store.GetAppLogErrorCountsAsync(AgentId, Window, _ct)).Should().Equal((T0.AddMinutes(-15), 1L), (T0.AddMinutes(-14), 3L));

        var jobEvents = await _store.GetAppLogEntriesAsync(AgentId, Window, "Backup", eventsOnly: true, 10, _ct);
        jobEvents.Select(e => e.Event).Should().Equal("upload:failed", "backup:end", "backup:start");
        jobEvents[1].Attributes.Should().Contain("thread", "Worker-1");
        jobEvents[1].SizeBytes.Should().Be(1 << 30);

        var jobEntries = await _store.GetAppLogJobEntriesAsync(AgentId, Window, "Backup", 10, _ct);
        jobEntries.Select(e => e.Event).Should().Equal("backup:start", "backup:end", "upload:failed");
        var jobRuns = AppLogJobs.Runs(jobEntries);
        jobRuns.Select(r => (r.Job, r.Instance, r.Outcome)).Should().Equal(
            ("upload", "Shop.7z", AppLogJobs.FailedOutcome), ("backup", "Shop", AppLogJobs.Succeeded));
        jobRuns[1].DurationMs.Should().Be(60_000);
        (await _store.GetAppLogJobEntriesAsync(AgentId, Window, "Web", 10, _ct)).Should().BeEmpty();
        (await _store.GetAppLogJobEntriesAsync(AgentId, Window, null, 2, _ct)).Select(e => e.Event).Should().Equal(["backup:end", "upload:failed"],
            "the limit keeps the newest entries");
        (await _store.GetAppLogEntriesAsync(AgentId, Window, null, eventsOnly: false, 10, _ct)).Single().Message.Should().Be("Unhandled exception");

        var runs = await _store.GetTaskRunsAsync(AgentId, Window, 10, _ct);
        runs.Select(r => r.Path).Should().Equal(@"\Other", @"\Backups\Nightly");
        runs[1].Duration.Should().Be(TimeSpan.FromMinutes(47));
        runs[0].Duration.Should().BeNull();

        (await _store.GetLatestSnapshotAsync(AgentId, BatchKinds.ScheduledTasks, ContractsJsonContext.Default.ScheduledTasksPayload, _ct))!
            .Tasks.Single().LastResult.Should().Be(1);
        (await _store.GetLatestSnapshotAsync(AgentId, BatchKinds.AppLogSources, ContractsJsonContext.Default.AppLogSourcesPayload, _ct))!
            .Sources.Single().Preset.Should().Be("Generic");
        (await _store.GetLatestSnapshotAsync("ffffffffffffffffffffffffffffffff", BatchKinds.ScheduledTasks, ContractsJsonContext.Default.ScheduledTasksPayload, _ct))
            .Should().BeNull();
    }

    [Fact]
    public async Task Retention_KeepsJobHistoryLongerThanRawLogLines()
    {
        await _store.IngestPageAsync(AgentId, Page(AllKinds(T0)), T0, _ct);

        await _store.ApplyRetentionAsync(T0.AddDays(40), metricsDays: 396, rawSamplesDays: 30, unknownDays: 90, queryStatsDays: 90, _ct);

        var all = new TimeRange(T0.AddDays(-1), T0.AddDays(1));
        (await _store.GetAppLogEntriesAsync(AgentId, all, null, eventsOnly: false, 10, _ct)).Should().BeEmpty();
        (await _store.GetAppLogEntriesAsync(AgentId, all, null, eventsOnly: true, 10, _ct)).Should().HaveCount(3);
        (await _store.GetWindowsEventsAsync(AgentId, all, null, false, 10, _ct)).Should().HaveCount(4);

        await _store.ApplyRetentionAsync(T0.AddDays(400), metricsDays: 396, rawSamplesDays: 30, unknownDays: 90, queryStatsDays: 90, _ct);

        (await _store.GetAppLogEntriesAsync(AgentId, all, null, eventsOnly: true, 10, _ct)).Should().BeEmpty();
        (await _store.GetWindowsEventsAsync(AgentId, all, null, false, 10, _ct)).Should().BeEmpty();
        (await _store.GetTaskRunsAsync(AgentId, all, 10, _ct)).Should().BeEmpty();
        (await _store.GetAppLogTotalsAsync(AgentId, all, _ct)).Should().BeEmpty();
        (await _store.GetLatestSnapshotAsync(AgentId, BatchKinds.ScheduledTasks, ContractsJsonContext.Default.ScheduledTasksPayload, _ct)).Should().BeNull();
    }
}
