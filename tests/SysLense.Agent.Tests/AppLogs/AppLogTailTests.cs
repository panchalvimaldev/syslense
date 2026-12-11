using System.Globalization;
using System.Text;
using System.Text.Json;
using SysLense.Agent.AppLogs;
using SysLense.Agent.Collectors;
using SysLense.Agent.Configuration;
using SysLense.Agent.Tests.Support;
using SysLense.Contracts;
using SysLense.Contracts.Payloads;
using SysLense.Core.Logs;
using SysLense.Core.Text;

namespace SysLense.Agent.Tests.AppLogs;

/// <summary>Writes generic-format log lines with timestamps inside the backfill window.</summary>
internal sealed class LogWriter(string path)
{
    public static readonly DateTime Base = new(DateTime.UtcNow.Ticks / TimeSpan.TicksPerMinute * TimeSpan.TicksPerMinute - TimeSpan.TicksPerHour, DateTimeKind.Utc);

    public static string Line(int second, string level, string message) =>
        $"[{Base.AddSeconds(second).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}] [{level}] {message}";

    public void Append(params string[] lines) => File.AppendAllText(path, string.Concat(lines.Select(l => l + "\r\n")));

    public void AppendRaw(string text) => File.AppendAllText(path, text);
}

public sealed class AppLogTailTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private static readonly TimeSpan Backfill = TimeSpan.FromHours(24);

    public void Dispose() => _dir.Dispose();

    private AppLogSourceTail Tail(string pattern = "*.log", int maxPerMinute = 300, int maxLinesPerEntry = 200, string? folder = null)
    {
        var format = AppLogFormat.Create(AppLogFixtures.Source("Generic"));
        return new AppLogSourceTail(format, folder ?? _dir.Path, pattern, false, TextRedactor.Default, new AppLogLimits(20, maxPerMinute, maxLinesPerEntry, 4000));
    }

    private static AppLogPassResult Pass(AppLogSourceTail tail, ref AppLogSourceState? state, int maxLines = 100_000)
    {
        var result = tail.Process(state, DateTime.UtcNow, Backfill, maxLines);
        state = result.State;
        return result;
    }

    [Fact]
    public void NewLines_AreRead_Incrementally_AndTheLastEntryWaitsForAQuietPass()
    {
        var log = new LogWriter(_dir.File("app.log"));
        log.Append(LogWriter.Line(0, "ERROR", "first"), LogWriter.Line(1, "ERROR", "second"));
        var tail = Tail();
        AppLogSourceState? state = null;

        Pass(tail, ref state).Entries.Select(e => e.Message).Should().Equal("first");
        Pass(tail, ref state).Entries.Select(e => e.Message).Should().Equal(["second"], "the file did not change since the previous pass");
        Pass(tail, ref state).Entries.Should().BeEmpty();

        log.Append(LogWriter.Line(2, "WARN", "third"), LogWriter.Line(3, "INFO", "fourth"));
        var r = Pass(tail, ref state);
        r.Entries.Select(e => e.Message).Should().Equal("third");
        Pass(tail, ref state).Entries.Should().BeEmpty("information is counted, not sent");
        state!.Files.Single().Offset.Should().Be(new FileInfo(_dir.File("app.log")).Length);
    }

    [Fact]
    public void StackTraces_ContinueAcrossPasses_UntilTheFileIsQuiet()
    {
        var log = new LogWriter(_dir.File("app.log"));
        log.Append(LogWriter.Line(0, "ERROR", "boom"), "System.Exception: boom", "   at A.B()");
        var tail = Tail();
        AppLogSourceState? state = null;

        Pass(tail, ref state).Entries.Should().BeEmpty();
        log.Append("   at C.D()");
        Pass(tail, ref state).Entries.Should().BeEmpty("the file grew: the trace may not be complete yet");

        var entry = Pass(tail, ref state).Entries.Should().ContainSingle().Subject;
        entry.Lines.Should().Be(4);
        entry.Message.Should().Be("boom\nSystem.Exception: boom\n   at A.B()\n   at C.D()");
    }

    [Fact]
    public void LongTraces_AreCapped_AndTheRestIsNeitherRejectedNorAnEntry()
    {
        var log = new LogWriter(_dir.File("app.log"));
        log.Append([LogWriter.Line(0, "ERROR", "boom"), .. Enumerable.Range(1, 10).Select(i => $"   at Frame{i}()"), LogWriter.Line(5, "ERROR", "next")]);
        var tail = Tail(maxLinesPerEntry: 3);
        AppLogSourceState? state = null;

        var entries = Pass(tail, ref state).Entries.Concat(Pass(tail, ref state).Entries).ToList();

        entries.Select(e => e.Lines).Should().Equal(4, 1);
        tail.LinesRejected.Should().Be(0);
    }

    [Fact]
    public void APartialLastLine_IsLeftForTheNextPass()
    {
        var log = new LogWriter(_dir.File("app.log"));
        log.AppendRaw(LogWriter.Line(0, "ERROR", "complete") + "\r\n" + LogWriter.Line(1, "ERROR", "half wr"));
        var tail = Tail();
        AppLogSourceState? state = null;

        Pass(tail, ref state);
        Pass(tail, ref state).Entries.Select(e => e.Message).Should().Equal("complete");
        log.AppendRaw("itten\r\n");
        Pass(tail, ref state);
        Pass(tail, ref state).Entries.Select(e => e.Message).Should().Equal("half written");
    }

    [Fact]
    public void RenameRolling_KeepsThePosition_WithoutDuplicates()
    {
        var log = new LogWriter(_dir.File("app.log"));
        log.Append(LogWriter.Line(0, "ERROR", "one"), LogWriter.Line(1, "ERROR", "two"));
        var tail = Tail(pattern: "app.log*");
        AppLogSourceState? state = null;
        var seen = new List<string>();
        void Run() => seen.AddRange(Pass(tail, ref state).Entries.Select(e => e.Message));

        Run();
        Run();
        File.Move(_dir.File("app.log"), _dir.File("app.log.1"));
        File.SetLastWriteTimeUtc(_dir.File("app.log.1"), DateTime.UtcNow.AddSeconds(-5));
        new LogWriter(_dir.File("app.log")).Append(LogWriter.Line(2, "ERROR", "three"));
        Run();
        Run();

        seen.Should().Equal("one", "two", "three");
        state!.Files.Select(f => f.Name).Should().BeEquivalentTo("app.log", "app.log.1");
    }

    [Fact]
    public void ADifferentFileWithTheSameFirstLine_IsNotMistakenForARename()
    {
        var header = LogWriter.Line(0, "INFO", "=== service started ===");
        new LogWriter(_dir.File("a.log")).Append(header, LogWriter.Line(1, "ERROR", "in a, quite a long message to make a.log longer"));
        var tail = Tail();
        AppLogSourceState? state = null;
        Pass(tail, ref state);
        Pass(tail, ref state);

        File.Delete(_dir.File("a.log"));
        new LogWriter(_dir.File("b.log")).Append(header, LogWriter.Line(2, "ERROR", "in b"));
        Pass(tail, ref state);

        Pass(tail, ref state).Entries.Select(e => e.Message).Should().Equal("in b");
    }

    [Fact]
    public void ATruncatedFile_IsReadAgainFromTheStart()
    {
        var path = _dir.File("app.log");
        var log = new LogWriter(path);
        log.Append(LogWriter.Line(0, "INFO", "header"), LogWriter.Line(1, "ERROR", "old error with a long message"), LogWriter.Line(2, "INFO", "x"));
        var tail = Tail();
        AppLogSourceState? state = null;
        Pass(tail, ref state);
        Pass(tail, ref state);

        File.WriteAllText(path, LogWriter.Line(0, "INFO", "header") + "\r\n" + LogWriter.Line(3, "ERROR", "new") + "\r\n");
        Pass(tail, ref state);

        Pass(tail, ref state).Entries.Select(e => e.Message).Should().Equal("new");
    }

    [Fact]
    public void Utf16Files_AreRead()
    {
        File.WriteAllText(_dir.File("app.log"), LogWriter.Line(0, "ERROR", "unicode ✓") + "\r\n" + LogWriter.Line(1, "INFO", "done") + "\r\n", Encoding.Unicode);
        var tail = Tail();
        AppLogSourceState? state = null;

        Pass(tail, ref state).Entries.Select(e => e.Message).Should().Equal("unicode ✓");
        tail.LinesParsed.Should().Be(2);
        tail.LinesRejected.Should().Be(0);
    }

    [Fact]
    public void EntriesAndFiles_OlderThanTheBackfill_AreIgnored()
    {
        File.WriteAllText(_dir.File("old.log"), LogWriter.Line(0, "ERROR", "old file") + "\r\n");
        File.SetLastWriteTimeUtc(_dir.File("old.log"), DateTime.UtcNow.AddDays(-3));
        var stale = LogWriter.Base.AddDays(-2).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        new LogWriter(_dir.File("app.log")).Append($"[{stale}] [ERROR] before the window", LogWriter.Line(0, "ERROR", "inside"), LogWriter.Line(1, "INFO", "end"));
        var tail = Tail();
        AppLogSourceState? state = null;

        var r = Pass(tail, ref state);

        r.Entries.Select(e => e.Message).Should().Equal("inside");
        r.Minutes.Sum(m => m.Total).Should().Be(1, "entries before the window are not counted, and the held-back last entry not yet");
        r.Status.FilesMatched.Should().Be(2);
        r.Status.FilesTracked.Should().Be(1);
    }

    [Fact]
    public void BusyMinutes_AreCapped_AndCountedAsDropped()
    {
        var log = new LogWriter(_dir.File("app.log"));
        log.Append([.. Enumerable.Range(0, 5).Select(i => LogWriter.Line(i, "ERROR", $"e{i}")), LogWriter.Line(90, "INFO", "later")]);
        var tail = Tail(maxPerMinute: 2);
        AppLogSourceState? state = null;

        var r = Pass(tail, ref state);

        r.Entries.Should().HaveCount(2);
        var minute = r.Minutes.Single(m => m.MinuteUtc == LogWriter.Base);
        minute.Should().Be(new AppLogMinute("test", LogWriter.Base, 5, 0, 5, 3));
    }

    [Fact]
    public void AMissingFolder_IsAProblem_NotAFailure()
    {
        var r = Tail(folder: _dir.File("nope")).Process(null, DateTime.UtcNow, Backfill, 1000);

        r.Status.Problem.Should().Be("Folder not found.");
        r.Entries.Should().BeEmpty();
    }

    [Fact]
    public void ALockedFile_KeepsItsPosition_AndIsReported()
    {
        var path = _dir.File("app.log");
        new LogWriter(path).Append(LogWriter.Line(0, "ERROR", "one"), LogWriter.Line(1, "INFO", "two"));
        var tail = Tail();
        AppLogSourceState? state = null;
        Pass(tail, ref state);
        var before = state!.Files.Single();

        AppLogPassResult locked;
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            locked = Pass(tail, ref state);
        }

        locked.Status.Problem.Should().Contain("app.log");
        state!.Files.Should().ContainSingle().Which.Should().Be(before);
    }
}

public sealed class AppLogCollectorTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    private AppLogCollector Collector(FakeBatchStore store, Action<AppLogSourceOptions>? configure = null) =>
        new(store, TestOptions.Live(o =>
        {
            var source = new AppLogSourceOptions { Name = "App", Folder = _dir.Path, TimeZone = "UTC", Preset = "Generic" };
            configure?.Invoke(source);
            o.Collectors.AppLogs.Sources.Add(source);
        }));

    private static List<AppLogEntry> Entries(FakeBatchStore store) => [.. store.Batches.Where(b => b.Kind == BatchKinds.AppLogEntries)
        .SelectMany(b => JsonSerializer.Deserialize(b.PayloadJson, ContractsJsonContext.Default.AppLogEntriesPayload)!.Entries)];

    [Fact]
    public async Task EntriesMinutesAndStatus_AreCommitted_WithThePosition()
    {
        new LogWriter(_dir.File("app.log")).Append(LogWriter.Line(0, "ERROR", "Password=hunter2 failed"), LogWriter.Line(1, "INFO", "ok"));
        var store = new FakeBatchStore();
        var collector = Collector(store);

        var context = new CollectorContext(DateTime.UtcNow);
        await collector.CollectAsync(context, TestContext.Current.CancellationToken);

        context.DegradedMessage.Should().BeNull();
        Entries(store).Should().ContainSingle().Which.Message.Should().Be("Password=*** failed");
        store.Batches.Select(b => b.Kind).Should().BeEquivalentTo([BatchKinds.AppLogEntries, BatchKinds.AppLogMinutes, BatchKinds.AppLogSources]);
        store.State.Should().ContainKey(AppLogCollector.StateKey("App"));
        var status = JsonSerializer.Deserialize(store.Batches.Single(b => b.Kind == BatchKinds.AppLogSources).PayloadJson,
            ContractsJsonContext.Default.AppLogSourcesPayload)!.Sources.Single();
        status.Should().Match<AppLogSourceStatus>(s => s.Name == "App" && s.FilesTracked == 1 && s.LinesParsed == 2 && s.Problem == null);
    }

    [Fact]
    public async Task ARestartedAgent_ContinuesWithoutDuplicates()
    {
        var log = new LogWriter(_dir.File("app.log"));
        log.Append(LogWriter.Line(0, "ERROR", "one"), LogWriter.Line(1, "ERROR", "two"));
        var store = new FakeBatchStore();
        var ct = TestContext.Current.CancellationToken;

        var first = Collector(store);
        await first.CollectAsync(new CollectorContext(DateTime.UtcNow), ct);
        await first.CollectAsync(new CollectorContext(DateTime.UtcNow), ct);

        log.Append(LogWriter.Line(2, "ERROR", "three"));
        var restarted = Collector(store);
        await restarted.CollectAsync(new CollectorContext(DateTime.UtcNow), ct);
        await restarted.CollectAsync(new CollectorContext(DateTime.UtcNow), ct);

        Entries(store).Select(e => e.Message).Should().Equal("one", "two", "three");
    }

    [Fact]
    public async Task AnIdlePass_WritesNothing()
    {
        new LogWriter(_dir.File("app.log")).Append(LogWriter.Line(0, "INFO", "one"));
        var store = new FakeBatchStore();
        var collector = Collector(store);
        var ct = TestContext.Current.CancellationToken;
        await collector.CollectAsync(new CollectorContext(DateTime.UtcNow), ct);
        await collector.CollectAsync(new CollectorContext(DateTime.UtcNow), ct);
        var commits = store.Commits;

        await collector.CollectAsync(new CollectorContext(DateTime.UtcNow), ct);

        store.Commits.Should().Be(commits);
    }

    [Fact]
    public async Task AnInvalidSource_IsDegraded_AndReportedInItsStatus()
    {
        var store = new FakeBatchStore();
        var context = new CollectorContext(DateTime.UtcNow);

        await Collector(store, s => s.Preset = "NoSuchPreset").CollectAsync(context, TestContext.Current.CancellationToken);

        context.DegradedMessage.Should().Contain("Source 'App'");
        var status = JsonSerializer.Deserialize(store.Batches.Single(b => b.Kind == BatchKinds.AppLogSources).PayloadJson,
            ContractsJsonContext.Default.AppLogSourcesPayload)!.Sources.Single();
        status.Problem.Should().Contain("NoSuchPreset");
    }

    [Fact]
    public void TheCollectorRuns_EvenWithoutSources_SoAFirstSourceSavedLaterIsRead()
    {
        new AppLogCollector(new FakeBatchStore(), TestOptions.Live()).Enabled.Should().BeTrue("sources can be saved while the service runs");
        Collector(new FakeBatchStore(), s => s.Enabled = false).Enabled.Should().BeTrue();
        new AppLogCollector(new FakeBatchStore(), TestOptions.Live(o => o.Collectors.AppLogs.Enabled = false)).Enabled.Should().BeFalse();
    }
}
