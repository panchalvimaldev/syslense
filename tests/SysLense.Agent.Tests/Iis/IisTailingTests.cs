using System.Diagnostics;
using System.Text;
using System.Text.Json;
using SysLense.Agent.Collectors;
using SysLense.Agent.Iis;
using SysLense.Agent.Storage;
using SysLense.Agent.Tests.Support;
using SysLense.Contracts;
using SysLense.Contracts.Payloads;

namespace SysLense.Agent.Tests.Iis;

public sealed class LogFileReaderTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void Reads_CompleteLines_AndLeavesAPartialLineForLater()
    {
        var path = _dir.File("a.log");
        File.WriteAllText(path, "one\r\ntwo\r\nthr");

        var first = LogFileReader.Read(path, 0, 100, long.MaxValue);
        first.Lines.Select(l => l.Text).Should().Equal("one", "two");
        first.EndOffset.Should().Be(10);
        first.Lines[1].Offset.Should().Be(5);
        first.ReachedEnd.Should().BeTrue("end of file; the partial line stays unread until it is completed");

        File.AppendAllText(path, "ee\r\n");
        var second = LogFileReader.Read(path, first.EndOffset, 100, long.MaxValue);
        second.Lines.Should().ContainSingle().Which.Text.Should().Be("three");
        second.ReachedEnd.Should().BeTrue();
    }

    [Fact]
    public void StripsTheBom_AndAcceptsBareLf()
    {
        var path = _dir.File("bom.log");
        File.WriteAllBytes(path, [.. Encoding.UTF8.GetPreamble(), .. "#Version: 1.0\nx\n"u8.ToArray()]);

        LogFileReader.Read(path, 0, 100, long.MaxValue).Lines.Select(l => l.Text).Should().Equal("#Version: 1.0", "x");
    }

    [Fact]
    public void HonoursTheLineBudget()
    {
        var path = _dir.File("many.log");
        File.WriteAllText(path, string.Concat(Enumerable.Range(0, 50).Select(i => $"line{i}\r\n")));

        var read = LogFileReader.Read(path, 0, 10, long.MaxValue);
        read.Lines.Should().HaveCount(10);
        read.ReachedEnd.Should().BeFalse();
        LogFileReader.Read(path, read.EndOffset, 100, long.MaxValue).Lines[0].Text.Should().Be("line10");
    }

    [Fact]
    public void ReportsTruncation()
    {
        var path = _dir.File("t.log");
        File.WriteAllText(path, "short\r\n");
        LogFileReader.Read(path, 1000, 100, long.MaxValue).Truncated.Should().BeTrue();
    }

    [Fact]
    public void ReadsAFileThatIisHoldsOpenForWriting()
    {
        var path = _dir.File("open.log");
        using var writer = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        writer.Write("a\r\nb\r\n"u8);
        writer.Flush();

        LogFileReader.Read(path, 0, 100, long.MaxValue).Lines.Should().HaveCount(2);
    }

    [Fact]
    public void AnExclusivelyLockedFile_Throws_IOException()
    {
        var path = _dir.File("locked.log");
        File.WriteAllText(path, "a\r\n");
        using var locker = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var act = () => LogFileReader.Read(path, 0, 100, long.MaxValue);
        act.Should().Throw<IOException>();
    }
}

/// <summary>Fixture timeline: W3SVC2 has 2025-11-25 (two #Fields blocks) and 2025-11-26 (two lines at 00:00).</summary>
/// <summary>Runs alone in this assembly: <see cref="ParsesAHundredThousandLines_Quickly"/> measures the process's CPU time.</summary>
[CollectionDefinition(nameof(CpuTimed), DisableParallelization = true)]
public sealed class CpuTimed;

[Collection(nameof(CpuTimed))]
public sealed class SiteLogTailTests : IDisposable
{
    internal static readonly DateTime Now = new(2025, 11, 26, 1, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Backfill = TimeSpan.FromHours(24);
    private static readonly TimeSpan FlushDelay = TimeSpan.FromMinutes(2);
    private readonly TempDirectory _dir = new();
    private readonly string _site;

    public SiteLogTailTests()
    {
        _site = CopySite(_dir.Path, "W3SVC2");
    }

    public void Dispose() => _dir.Dispose();

    internal static string CopySite(string root, string name)
    {
        var target = Path.Combine(root, name);
        Directory.CreateDirectory(target);
        foreach (var f in Directory.GetFiles(Path.Combine(IisFixtures.Root, name)))
        {
            var dest = Path.Combine(target, Path.GetFileName(f));
            File.Copy(f, dest);
            // A day's log is last written at the end of that day (UTC file names).
            var day = DateTime.ParseExact(Path.GetFileNameWithoutExtension(f)[4..], "yyMMdd", null);
            File.SetLastWriteTimeUtc(dest, DateTime.SpecifyKind(day.AddHours(23).AddMinutes(59), DateTimeKind.Utc));
        }

        var today = Path.Combine(target, "u_ex251126.log");
        if (File.Exists(today))
        {
            File.SetLastWriteTimeUtc(today, new DateTime(2025, 11, 26, 0, 1, 0, DateTimeKind.Utc));
        }
        return target;
    }

    private SiteLogTail Tail(IisTailState? state = null) =>
        new(2, _site, state, new IisAggregationLimits(), new IisRedactor([], false, null));

    private static long Total(IisFlushResult r) => r.Requests.Where(x => x.Url is null).Sum(x => x.Count);

    private string Day2 => Path.Combine(_site, "u_ex251126.log");

    [Fact]
    public void FirstPass_ReadsBothFiles_FollowingRollover()
    {
        var tail = Tail();
        var pass = tail.Process(Now, Backfill, FlushDelay, 10_000, long.MaxValue);

        Total(pass.Output).Should().Be(13);
        tail.LinesParsed.Should().Be(13);
        tail.LinesRejected.Should().Be(1, "the fixture has one garbage line");
        pass.State.File.Should().Be("u_ex251126.log");
        pass.State.Offset.Should().Be(new FileInfo(Day2).Length);
        tail.BytesBehind.Should().Be(0);
        pass.Problem.Should().BeNull();
    }

    [Fact]
    public void FieldsChange_MidFile_IsFollowed_AndMissingBytesStayNull()
    {
        var pass = Tail().Process(Now, Backfill, FlushDelay, 10_000, long.MaxValue);
        var totals = pass.Output.Requests.Where(r => r.Url is null).ToDictionary(r => r.MinuteUtc);

        var before = totals[new DateTime(2025, 11, 25, 10, 29, 0, DateTimeKind.Utc)];
        before.BytesSent.Should().BeNull("sc-bytes was not logged before 11:00");
        before.TimeP95Ms.Should().Be(6120);
        var after = totals[new DateTime(2025, 11, 25, 11, 0, 0, DateTimeKind.Utc)];
        after.BytesSent.Should().Be(6150 + 6020 + 15000 + 120);

        pass.Output.Clients.Should().Contain(c => c.Client == "192.0.2.44", "X-Forwarded-For wins over the proxy's c-ip");
    }

    [Fact]
    public void ResumingFromState_ReadsOnlyNewLines()
    {
        var first = Tail().Process(Now, Backfill, FlushDelay, 10_000, long.MaxValue);

        File.AppendAllText(Day2, "2025-11-26 00:58:00 10.0.0.5 GET /new - 443 - 203.0.113.20 Sync/2.1 - app.example.org 200 0 0 10 10 5 -\r\n");
        var resumed = Tail(first.State).Process(Now.AddMinutes(10), Backfill, FlushDelay, 10_000, long.MaxValue);

        resumed.LinesRead.Should().Be(1);
        resumed.Output.Requests.Should().Contain(r => r.Url == "/new");
        Total(resumed.Output).Should().Be(1);
    }

    [Fact]
    public void AnOpenMinute_IsReReadAfterRestart_NotLostOrDuplicated()
    {
        var early = new DateTime(2025, 11, 26, 0, 1, 0, DateTimeKind.Utc);
        var first = Tail().Process(early, Backfill, FlushDelay, 10_000, long.MaxValue);
        Total(first.Output).Should().Be(11, "minute 00:00 of the new day is still open");
        first.State.File.Should().Be("u_ex251126.log");
        first.State.Offset.Should().BeLessThan(new FileInfo(Day2).Length);

        var json = JsonSerializer.Serialize(first.State, AgentStateJsonContext.Default.IisTailState);
        var restored = JsonSerializer.Deserialize(json, AgentStateJsonContext.Default.IisTailState);
        var second = Tail(restored).Process(Now, Backfill, FlushDelay, 10_000, long.MaxValue);

        Total(second.Output).Should().Be(2);
        second.Output.Requests.Should().OnlyContain(r => r.MinuteUtc == new DateTime(2025, 11, 26, 0, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void APartialLine_IsReadOnceComplete()
    {
        var tail = Tail();
        tail.Process(Now, Backfill, FlushDelay, 10_000, long.MaxValue);

        File.AppendAllText(Day2, "2025-11-26 00:59:00 10.0.0.5 GET /half - 443 - 203.0.113.20 Sync/2.1 - app.exa");
        tail.Process(Now.AddMinutes(10), Backfill, FlushDelay, 10_000, long.MaxValue).LinesRead.Should().Be(0);

        File.AppendAllText(Day2, "mple.org 200 0 0 10 10 5 -\r\n");
        var pass = tail.Process(Now.AddMinutes(10), Backfill, FlushDelay, 10_000, long.MaxValue);
        pass.Output.Requests.Should().Contain(r => r.Url == "/half");
        tail.LinesRejected.Should().Be(1, "no new rejects");
    }

    [Fact]
    public void ATruncatedFile_IsReadAgainFromTheStart()
    {
        var tail = Tail();
        tail.Process(Now, Backfill, FlushDelay, 10_000, long.MaxValue);

        var lines = File.ReadAllLines(Day2);
        File.WriteAllText(Day2, string.Join("\r\n", lines[..5]) + "\r\n");   // header + first line only
        var pass = tail.Process(Now.AddMinutes(10), Backfill, FlushDelay, 10_000, long.MaxValue);

        Total(pass.Output).Should().Be(1);
    }

    [Fact]
    public void ADeletedFile_MovesOnToTheNext()
    {
        var state = new IisTailState("u_ex251125.log", 200, null, new DateTime(2025, 11, 25, 0, 0, 0, DateTimeKind.Utc));
        File.Delete(Path.Combine(_site, "u_ex251125.log"));

        var pass = Tail(state).Process(Now, Backfill, FlushDelay, 10_000, long.MaxValue);

        Total(pass.Output).Should().Be(2);
        pass.State.File.Should().Be("u_ex251126.log");
    }

    [Fact]
    public void FirstRun_OnlyBackfillsTheConfiguredWindow()
    {
        var now = new DateTime(2025, 11, 26, 0, 30, 0, DateTimeKind.Utc);
        var pass = Tail().Process(now, TimeSpan.FromHours(1), FlushDelay, 10_000, long.MaxValue);

        Total(pass.Output).Should().Be(2, "yesterday's lines are older than the one-hour backfill");
    }

    [Fact]
    public void NoLogs_IsQuiet_AndAMissingFolderIsExplained()
    {
        Directory.Delete(_site, recursive: true);
        var pass = Tail().Process(Now, Backfill, FlushDelay, 10_000, long.MaxValue);
        pass.Problem.Should().Contain("not found");
        pass.Degraded.Should().BeFalse();

        Directory.CreateDirectory(_site);
        Tail().Process(Now, Backfill, FlushDelay, 10_000, long.MaxValue).Output.IsEmpty.Should().BeTrue();
    }

    [Fact]
    public void ALockedFile_DegradesWithoutLosingThePosition()
    {
        var tail = Tail();
        using (new FileStream(Path.Combine(_site, "u_ex251125.log"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var pass = tail.Process(Now, Backfill, FlushDelay, 10_000, long.MaxValue);
            pass.Degraded.Should().BeTrue();
            pass.Problem.Should().Contain("u_ex251125.log");
            pass.State.Offset.Should().Be(0);
        }

        Total(tail.Process(Now, Backfill, FlushDelay, 10_000, long.MaxValue).Output).Should().Be(13);
    }

    [Fact]
    public void ParsesAHundredThousandLines_Quickly()
    {
        var path = Path.Combine(_site, "u_ex251127.log");
        var sb = new StringBuilder(IisFixtures.FullFields).Append("\r\n");
        var start = new DateTime(2025, 11, 27, 0, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < 100_000; i++)
        {
            var ts = start.AddMilliseconds(i * 500L);
            sb.Append(ts.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture))
              .Append(" 10.0.0.5 GET /api/item/").Append(i % 977).Append(" - 443 - 198.51.100.").Append(i % 200)
              .Append(" Mozilla/5.0 - app.example.org 200 0 0 1000 200 ").Append(i % 3000).Append(" -\r\n");
        }

        File.WriteAllText(path, sb.ToString());
        foreach (var f in Directory.GetFiles(_site, "u_ex2511*.log").Where(f => f != path))
        {
            File.Delete(f);
        }

        // CPU time, not wall-clock time: what the Agent's < 1% CPU target is about, and unaffected by other test
        // processes competing for the CPU (wall time grew from 2 s to 14 s in a full parallel 'dotnet test').
        var tail = Tail();
        var cpu = Environment.CpuUsage.TotalTime;
        var pass = tail.Process(start.AddDays(1), Backfill, FlushDelay, 200_000, long.MaxValue);
        cpu = Environment.CpuUsage.TotalTime - cpu;

        tail.LinesParsed.Should().Be(100_000);
        Total(pass.Output).Should().Be(100_000);
        cpu.Should().BeLessThan(TimeSpan.FromSeconds(10), "the agent must keep up with busy sites at < 1% CPU");
    }
}

public sealed class IisCollectorTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly string _config;

    public IisCollectorTests()
    {
        SiteLogTailTests.CopySite(_dir.Path, "W3SVC1");
        SiteLogTailTests.CopySite(_dir.Path, "W3SVC2");
        _config = _dir.File("applicationHost.config");
        File.WriteAllText(_config, File.ReadAllText(Path.Combine(IisFixtures.Root, "applicationHost.config"))
            .Replace("%SYSLENSE_LOGROOT%", _dir.Path, StringComparison.Ordinal));
    }

    public void Dispose() => _dir.Dispose();

    private IisCollector Collector(FakeBatchStore store, Action<SysLense.Agent.Configuration.IisCollectorOptions>? configure = null) =>
        new(store, TestOptions.Create(o =>
        {
            o.Collectors.Iis.ConfigPath = _config;
            configure?.Invoke(o.Collectors.Iis);
        }));

    private static List<T> Payloads<T>(FakeBatchStore store, string kind, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) =>
        store.Batches.Where(b => b.Kind == kind).Select(b => JsonSerializer.Deserialize(b.PayloadJson, type)!).ToList();

    private static long Requests(FakeBatchStore store) =>
        Payloads(store, BatchKinds.IisRequests, ContractsJsonContext.Default.IisRequestsPayload)
            .SelectMany(p => p.Rows).Where(r => r.Url is null).Sum(r => r.Count);

    [Fact]
    public async Task Collect_EmitsAllFourKinds_InOneCommit()
    {
        var store = new FakeBatchStore();
        var ctx = new CollectorContext(SiteLogTailTests.Now);
        await Collector(store).CollectAsync(ctx, _ct);

        store.Commits.Should().Be(1);
        store.Batches.Select(b => b.Kind).Should().BeEquivalentTo(
            [BatchKinds.IisRequests, BatchKinds.IisClients, BatchKinds.IisSamples, BatchKinds.IisSites]);
        Requests(store).Should().Be(13 + 2, "site 2 has 13 lines, site 1 has 2");
        ctx.DegradedMessage.Should().BeNull();
        store.State.Keys.Should().Contain([IisCollector.TailStateKey(1), IisCollector.TailStateKey(2)]);

        var sites = Payloads(store, BatchKinds.IisSites, ContractsJsonContext.Default.IisSitesPayload).Single();
        sites.IisInstalled.Should().BeTrue();
        sites.Sites.Should().HaveCount(5);
        sites.Sites[0].MissingUsefulFields.Should().Equal("sc-bytes", "cs-bytes", "cs-host");
        sites.Sites[1].MissingUsefulFields.Should().BeEmpty();
        sites.Sites[1].LinesParsed.Should().Be(13);
        sites.Sites[2].Problem.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task Samples_AreRedacted_ByDefault()
    {
        var store = new FakeBatchStore();
        await Collector(store).CollectAsync(new CollectorContext(SiteLogTailTests.Now), _ct);

        var samples = Payloads(store, BatchKinds.IisSamples, ContractsJsonContext.Default.IisSamplesPayload).SelectMany(p => p.Samples).ToList();
        samples.Should().NotBeEmpty();
        samples.Should().OnlyContain(s => s.UserName == null && s.UriQuery == null);
        samples.Should().Contain(s => s.UriStem == "/api/Users/{email}/save" && s.Status == 500);
        store.Batches.Should().NotContain(b => b.PayloadJson.Contains("secret", StringComparison.Ordinal)
            || b.PayloadJson.Contains("jane.doe", StringComparison.Ordinal) || b.PayloadJson.Contains("alice", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARestart_ResumesWithoutDuplicates()
    {
        var store = new FakeBatchStore();
        await Collector(store).CollectAsync(new CollectorContext(SiteLogTailTests.Now), _ct);
        var before = Requests(store);

        await Collector(store).CollectAsync(new CollectorContext(SiteLogTailTests.Now.AddMinutes(1)), _ct);

        Requests(store).Should().Be(before);
    }

    [Fact]
    public async Task Shutdown_FlushesOpenMinutes_AndMovesPastThem()
    {
        var store = new FakeBatchStore();
        var early = new DateTime(2025, 11, 26, 0, 1, 0, DateTimeKind.Utc);
        var collector = Collector(store);
        await collector.CollectAsync(new CollectorContext(early), _ct);
        Requests(store).Should().Be(11 + 2);

        await collector.FlushAsync(new CollectorContext(early), _ct);
        Requests(store).Should().Be(15);

        await Collector(store).CollectAsync(new CollectorContext(SiteLogTailTests.Now), _ct);
        Requests(store).Should().Be(15, "flushed minutes are not read again");
    }

    [Fact]
    public async Task ClientIps_CanBeHashed_WithAPersistedSalt()
    {
        var store = new FakeBatchStore();
        await Collector(store, o => o.HashClientIps = true).CollectAsync(new CollectorContext(SiteLogTailTests.Now), _ct);
        store.State.Should().ContainKey(IisCollector.SaltStateKey);

        var clients = Payloads(store, BatchKinds.IisClients, ContractsJsonContext.Default.IisClientsPayload).SelectMany(p => p.Rows).ToList();
        clients.Should().OnlyContain(c => c.Client.StartsWith("h:", StringComparison.Ordinal));
        store.Batches.Should().NotContain(b => b.PayloadJson.Contains("203.0.113.10", StringComparison.Ordinal));

        var salt = store.State[IisCollector.SaltStateKey];
        await File.AppendAllTextAsync(Path.Combine(_dir.Path, "W3SVC2", "u_ex251126.log"),
            "2025-11-26 00:30:00 10.0.0.5 GET /x - 443 - 203.0.113.20 Sync/2.1 - app.example.org 200 0 0 1 1 1 -\r\n", _ct);
        await Collector(store, o => o.HashClientIps = true).CollectAsync(new CollectorContext(SiteLogTailTests.Now), _ct);

        store.State[IisCollector.SaltStateKey].Should().Be(salt);
        var hashes = Payloads(store, BatchKinds.IisClients, ContractsJsonContext.Default.IisClientsPayload)
            .SelectMany(p => p.Rows).Where(c => c.TopUrls.Any(u => u.Url == "/itemsyncv3" || u.Url == "/x")).Select(c => c.Client).Distinct();
        hashes.Should().ContainSingle("the same client hashes the same way after a restart");
    }

    [Fact]
    public async Task NoIis_IsNotAnError()
    {
        var store = new FakeBatchStore();
        var ctx = new CollectorContext(SiteLogTailTests.Now);
        await Collector(store, o => o.ConfigPath = _dir.File("missing.config")).CollectAsync(ctx, _ct);

        ctx.DegradedMessage.Should().BeNull();
        var sites = Payloads(store, BatchKinds.IisSites, ContractsJsonContext.Default.IisSitesPayload).Single();
        sites.IisInstalled.Should().BeFalse();
        sites.Sites.Should().BeEmpty();
    }

    [Fact]
    public async Task ABrokenConfig_Degrades()
    {
        await File.WriteAllTextAsync(_config, "<configuration><broken", _ct);
        var store = new FakeBatchStore();
        var ctx = new CollectorContext(SiteLogTailTests.Now);
        await Collector(store).CollectAsync(ctx, _ct);

        ctx.DegradedMessage.Should().Contain("applicationHost.config");
        Payloads(store, BatchKinds.IisSites, ContractsJsonContext.Default.IisSitesPayload).Single().Problem.Should().NotBeNull();
    }

    [Fact]
    public async Task TheSitesSnapshot_IsOnlyResentWhenItChanges()
    {
        var store = new FakeBatchStore();
        var collector = Collector(store);
        await collector.CollectAsync(new CollectorContext(SiteLogTailTests.Now), _ct);
        await collector.CollectAsync(new CollectorContext(SiteLogTailTests.Now.AddSeconds(30)), _ct);

        store.Batches.Count(b => b.Kind == BatchKinds.IisSites).Should().Be(1);
        await collector.CollectAsync(new CollectorContext(SiteLogTailTests.Now.AddMinutes(61)), _ct);
        store.Batches.Count(b => b.Kind == BatchKinds.IisSites).Should().Be(2, "it is re-sent hourly");
    }
}
