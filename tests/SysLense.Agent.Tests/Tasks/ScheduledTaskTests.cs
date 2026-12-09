using System.Text.Json;
using System.Xml.Linq;
using SysLense.Agent.Collectors;
using SysLense.Agent.Configuration;
using SysLense.Agent.Tasks;
using SysLense.Agent.Tests.Support;
using SysLense.Agent.Windows;
using SysLense.Contracts;
using SysLense.Contracts.Payloads;

namespace SysLense.Agent.Tests.Tasks;

internal static class TaskFixtures
{
    public static string Xml(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "tasks", name));
}

public class TaskXmlTests
{
    [Fact]
    public void NightlyBackup_IsDescribed_WithTheArgumentPasswordMasked()
    {
        var def = TaskXml.Parse(TaskFixtures.Xml("nightly-backup.xml"));

        def.Author.Should().Be(@"EXAMPLE\ops-admin");
        def.RunAs.Should().Be("S-1-5-18");
        def.Triggers.Should().Equal("Daily at 04:00");
        def.Actions.Should().Equal("\"C:\\Program Files\\ExampleArchiver\\ArchiverCli.exe\" --job nightly --password *** --target offsite");
        def.ExecutionTimeLimit.Should().Be("PT72H");
    }

    [Fact]
    public void WeeklyMaintenance_HasEveryTriggerKind_AndUnlimitedRunTime()
    {
        var def = TaskXml.Parse(TaskFixtures.Xml("weekly-maintenance.xml"));

        def.Author.Should().BeNull();
        def.RunAs.Should().Be(@"EXAMPLE\svc-maint");
        def.Triggers.Should().Equal(
            "Weekly on Mon, Wed at 02:30, repeating every 15 min for 2 h",
            "Monthly on day 1, 15 of Jan, Jul at 03:00",
            "Once at 2025-12-24 18:00 (trigger disabled)");
        def.Actions.Should().Equal(
            "powershell.exe -NoProfile -File C:\\Scripts\\cleanup.ps1 -ConnectionString \"Server=db01;Password=***;\"",
            "C:\\Scripts\\notify.cmd");
        def.ExecutionTimeLimit.Should().BeNull("PT0S means no limit");
    }

    [Fact]
    public void StartupTask_ShowsBootLogonAndMonthDayOfWeekTriggers()
    {
        var def = TaskXml.Parse(TaskFixtures.Xml("startup.xml"));

        def.RunAs.Should().Be("S-1-5-32-544");
        def.Triggers.Should().Equal("At startup after 5 min", "At log on of a specific user", "Monthly on the first, last Sun at 06:00");
        def.Actions.Should().Equal("COM handler {01575CFE-9A55-4003-A5E1-F38D1EBDCBE1}");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void AMissingDefinition_IsEmpty(string? xml) =>
        TaskXml.Parse(xml).Should().BeEquivalentTo(new TaskDefinitionInfo(null, null, [], [], null));

    [Fact]
    public void AnUnreadableDefinition_SaysSo() =>
        TaskXml.Parse("<Task><broken").Triggers.Should().Equal("(definition could not be read)");

    [Fact]
    public void LongActions_AreTruncated()
    {
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        var exec = new XElement(ns + "Exec", new XElement(ns + "Command", "a.exe"), new XElement(ns + "Arguments", new string('x', 800)));

        TaskXml.Action(exec, ns).Should().HaveLength(501).And.EndWith("…");
    }

    [Theory]
    [InlineData("PT15M", "15 min")]
    [InlineData("P1D", "1 day")]
    [InlineData("P3D", "3 days")]
    [InlineData("PT1H30M", "1 h 30 min")]
    [InlineData("PT0S", "0 s")]
    [InlineData("garbage", "garbage")]
    public void Spans_AreReadable(string iso, string text) => TaskXml.Span(iso).Should().Be(text);

    [Theory]
    [InlineData("S-1-5-18", "SYSTEM")]
    [InlineData("S-1-5-20", "NETWORK SERVICE")]
    [InlineData("S-1-5-32-544", "Administrators")]
    [InlineData(@"EXAMPLE\svc", @"EXAMPLE\svc")]
    [InlineData(null, null)]
    public void WellKnownAccounts_HaveNames(string? sid, string? name) => TaskXml.WellKnownAccount(sid).Should().Be(name);
}

public class ScheduledTaskResultsTests
{
    [Theory]
    [InlineData(null, null, false)]
    [InlineData(ScheduledTaskResults.HasNotRun, null, false)]
    [InlineData(0, "Success", false)]
    [InlineData(ScheduledTaskResults.Running, "Running", false)]
    [InlineData(1, "Exit code 1", true)]
    [InlineData(-1, "Exit code -1", true)]
    [InlineData(0x41306, "Terminated by a user or the time limit", true)]
    [InlineData(unchecked((int)0x80070005), "Failed: access denied", true)]
    [InlineData(unchecked((int)0x8007000E), "Error 0x8007000E", true)]
    public void Results_AreDescribed(int? result, string? text, bool failure)
    {
        ScheduledTaskResults.Describe(result).Should().Be(text);
        ScheduledTaskResults.IsFailure(result).Should().Be(failure);
    }

    [Theory]
    [InlineData(1, "Disabled")]
    [InlineData(3, "Ready")]
    [InlineData(4, "Running")]
    [InlineData(0, "Unknown")]
    public void States_AreNamed(int state, string name) => ScheduledTaskResults.State(state).Should().Be(name);
}

public class TaskSchedulerHelpersTests
{
    [Theory]
    [InlineData(@"\Microsoft", true)]
    [InlineData(@"\Microsoft\Windows\Defrag", true)]
    [InlineData(@"\microsoft\windows", true)]
    [InlineData(@"\MicrosoftEdgeUpdateTaskMachineCore", false)]
    [InlineData(@"\Backups\Nightly backup", false)]
    public void Folders_AreExcludedWithTheirSubfolders(string path, bool excluded) =>
        TaskSchedulerSource.IsExcluded(path, [@"\Microsoft"]).Should().Be(excluded);

    [Fact]
    public void OleDates_AreLocalTimes_AndNeverIsNull()
    {
        TaskSchedulerSource.FromOleDate(0).Should().BeNull();
        TaskSchedulerSource.FromOleDate(new DateTime(1999, 11, 30).ToOADate()).Should().BeNull();
        var local = new DateTime(2025, 11, 25, 4, 0, 0, DateTimeKind.Local);

        TaskSchedulerSource.FromOleDate(local.ToOADate()).Should().Be(local.ToUniversalTime());
    }
}

public class TaskRunTrackerTests
{
    private static readonly DateTime T0 = new(2025, 11, 25, 4, 0, 0, DateTimeKind.Utc);
    private const string Path = @"\Backups\Nightly backup";

    private static RawScheduledTask Task(DateTime? lastRun, int state = 3, int? result = 0) =>
        new(Path, null, state, true, lastRun, result, null, 0);

    [Fact]
    public void TheFirstCheck_ReportsNoRuns()
    {
        var (runs, seen) = TaskRunTracker.Update(new Dictionary<string, TaskSeen>(), [Task(T0)], T0.AddHours(1));

        runs.Should().BeEmpty();
        seen[Path].Should().Be(new TaskSeen(T0, false));
    }

    [Fact]
    public void ARunSeenRunning_EndsAtTheFirstCheckItIsNoLongerRunning()
    {
        var (_, seen) = TaskRunTracker.Update(new Dictionary<string, TaskSeen>(), [Task(T0.AddDays(-1))], T0.AddMinutes(-1));
        (var runs, seen) = TaskRunTracker.Update(seen, [Task(T0, state: 4, result: ScheduledTaskResults.Running)], T0.AddMinutes(1));
        runs.Should().BeEmpty();

        (runs, _) = TaskRunTracker.Update(seen, [Task(T0, result: 1)], T0.AddMinutes(47));

        runs.Should().Equal(new ScheduledTaskRun(Path, T0, T0.AddMinutes(47), 1, "Exit code 1"));
    }

    [Fact]
    public void ARunBetweenTwoChecks_HasNoEnd()
    {
        var previous = new Dictionary<string, TaskSeen> { [Path] = new(T0.AddDays(-1), false) };

        var (runs, _) = TaskRunTracker.Update(previous, [Task(T0, result: 0)], T0.AddMinutes(1));

        runs.Should().Equal(new ScheduledTaskRun(Path, T0, null, 0, "Success"));
    }

    [Fact]
    public void ARunningTaskThatStartedAgain_ClosesTheEarlierRun()
    {
        var previous = new Dictionary<string, TaskSeen> { [Path] = new(T0, true) };

        var (runs, _) = TaskRunTracker.Update(previous, [Task(T0.AddMinutes(15), state: 4, result: ScheduledTaskResults.Running)], T0.AddMinutes(16));

        runs.Should().Equal(new ScheduledTaskRun(Path, T0, T0.AddMinutes(16), null, "Finished (result overwritten by a newer run)"));
    }
}

/// <summary>A task scheduler in memory.</summary>
internal sealed class FakeTaskSource : IScheduledTaskSource
{
    public List<RawScheduledTask> Tasks { get; } = [];

    public Exception? Failure { get; set; }

    public IReadOnlyCollection<string>? LastExcluded { get; private set; }

    public (IReadOnlyList<RawScheduledTask> Tasks, IReadOnlyList<string> Problems) Read(IReadOnlyCollection<string> excludedFolders)
    {
        LastExcluded = excludedFolders;
        return Failure is not null ? throw Failure : (Tasks.ToList(), []);
    }

    public string? ResolveAccount(string sid) => sid == "S-1-5-21-1-2-3-1001" ? @"EXAMPLE\svc-backup" : null;
}

public class ScheduledTasksCollectorTests
{
    private static readonly DateTime Now = new(2025, 11, 25, 5, 0, 0, DateTimeKind.Utc);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static RawScheduledTask Nightly(DateTime lastRun, int state = 3, int? result = 0) =>
        new(@"\Backups\Nightly backup", TaskFixtures.Xml("nightly-backup.xml"), state, true, lastRun, result, lastRun.AddDays(1), 0);

    private static ScheduledTasksPayload LastSnapshot(FakeBatchStore store) =>
        JsonSerializer.Deserialize(store.Batches.Last(b => b.Kind == BatchKinds.ScheduledTasks).PayloadJson, ContractsJsonContext.Default.ScheduledTasksPayload)!;

    [Fact]
    public async Task TheTaskList_IsSent_WithReadableDetails_AndMicrosoftTasksExcluded()
    {
        var source = new FakeTaskSource();
        source.Tasks.Add(Nightly(Now.AddHours(-1), result: 1));
        var store = new FakeBatchStore();

        await new ScheduledTasksCollector(store, source, TestOptions.Create()).CollectAsync(new CollectorContext(Now), Ct);

        source.LastExcluded.Should().Equal(@"\Microsoft");
        var task = LastSnapshot(store).Tasks.Single();
        task.Should().Match<ScheduledTaskInfo>(t => t.RunAs == "SYSTEM" && t.State == "Ready" && t.LastResult == 1 && t.LastResultText == "Exit code 1"
            && t.Triggers.Single() == "Daily at 04:00" && t.Actions.Single().Contains("--password ***"));
        store.State.Should().ContainKey(ScheduledTasksCollector.StateKey);
    }

    [Fact]
    public async Task RunsAreReported_AndTheListIsOnlyResentWhenItChanges()
    {
        var source = new FakeTaskSource();
        source.Tasks.Add(Nightly(Now.AddDays(-1)));
        var store = new FakeBatchStore();
        var collector = new ScheduledTasksCollector(store, source, TestOptions.Create());

        await collector.CollectAsync(new CollectorContext(Now), Ct);
        source.Tasks[0] = Nightly(Now.AddMinutes(1), state: 4, result: ScheduledTaskResults.Running);
        await collector.CollectAsync(new CollectorContext(Now.AddMinutes(2)), Ct);
        source.Tasks[0] = Nightly(Now.AddMinutes(1));
        await collector.CollectAsync(new CollectorContext(Now.AddMinutes(30)), Ct);
        var commits = store.Commits;
        await collector.CollectAsync(new CollectorContext(Now.AddMinutes(31)), Ct);

        store.Commits.Should().Be(commits, "nothing changed");
        var runs = store.Batches.Where(b => b.Kind == BatchKinds.ScheduledTaskRuns)
            .SelectMany(b => JsonSerializer.Deserialize(b.PayloadJson, ContractsJsonContext.Default.ScheduledTaskRunsPayload)!.Runs).ToList();
        runs.Should().Equal(new ScheduledTaskRun(@"\Backups\Nightly backup", Now.AddMinutes(1), Now.AddMinutes(30), 0, "Success"));
        store.Batches.Count(b => b.Kind == BatchKinds.ScheduledTasks).Should().Be(3, "first list, then the result changed to Running and back");
    }

    [Fact]
    public void RunAsSids_AreResolved()
    {
        var source = new FakeTaskSource();
        source.Tasks.Add(new RawScheduledTask(@"\Other", TaskFixtures.Xml("nightly-backup.xml").Replace("S-1-5-18", "S-1-5-21-1-2-3-1001", StringComparison.Ordinal),
            3, true, null, ScheduledTaskResults.HasNotRun, null, 0));
        var collector = new ScheduledTasksCollector(new FakeBatchStore(), source, TestOptions.Create());

        var info = collector.Describe(source.Tasks[0]);

        info.RunAs.Should().Be(@"EXAMPLE\svc-backup");
        info.LastResult.Should().BeNull("the task never ran");
    }

    [Fact]
    public async Task AnUnreadableScheduler_IsDegraded_AndReported()
    {
        var source = new FakeTaskSource { Failure = new UnauthorizedAccessException("Access is denied.") };
        var store = new FakeBatchStore();
        var context = new CollectorContext(Now);

        await new ScheduledTasksCollector(store, source, TestOptions.Create(o => o.Collectors.ScheduledTasks.IncludeMicrosoft = true))
            .CollectAsync(context, Ct);

        source.LastExcluded.Should().BeEmpty();
        context.DegradedMessage.Should().Contain("Access is denied.");
        LastSnapshot(store).Problem.Should().Contain("Task Scheduler could not be read");
        store.State.Should().NotContainKey(ScheduledTasksCollector.StateKey, "what was seen before must not be forgotten");
    }
}

[Trait("Category", "Integration")]
public class TaskSchedulerSourceIntegrationTests
{
    [Fact]
    public void TheLocalScheduler_CanBeReadOnly()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows only.");
        }

        var (tasks, _) = new TaskSchedulerSource().Read([]);

        tasks.Should().NotBeEmpty("every Windows installation has built-in tasks");
        tasks.Should().OnlyContain(t => t.Path.StartsWith('\\'));
        tasks.Where(t => t.Xml != null).Select(t => TaskXml.Parse(t.Xml)).Should().NotBeEmpty();
    }
}
