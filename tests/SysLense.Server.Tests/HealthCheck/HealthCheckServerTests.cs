using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SysLense.Contracts;
using SysLense.Contracts.Api;
using SysLense.Contracts.Payloads;
using SysLense.Core.HealthCheck;
using SysLense.Server.Agents;
using SysLense.Server.Configuration;
using SysLense.Server.HealthCheck;
using SysLense.Server.Hosting;
using SysLense.Server.Storage;
using SysLense.Server.Tests.Support;
using SysLense.Server.Toolbox;
using static SysLense.Server.Tests.Support.TestData;

namespace SysLense.Server.Tests.HealthCheck;

/// <summary>Runner, notes, saved reports, schedule and settings; and the rules the two scenarios do not reach.</summary>
public sealed class HealthCheckServerTests : IDisposable
{
    private static readonly DateTime T = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
    private readonly TempDirectory _dir = new();
    private readonly DuckDbStore _store;
    private readonly ManualClock _clock = Clock(T);
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    public HealthCheckServerTests() => _store = Store(_dir);

    public void Dispose()
    {
        _store.Dispose();
        _dir.Dispose();
    }

    private ServiceProvider Services(Action<ServerOptions>? configure = null) =>
        new ServiceCollection().AddLogging().AddSingleton(_store).AddSingleton<TimeProvider>(_clock).AddSingleton<IOptionsMonitor<ServerOptions>>(Options(configure))
            .AddToolbox().AddSingleton<HealthCheckRunner>().AddSingleton<HealthScheduler>().BuildServiceProvider();

    private Task<IngestResult> LoadAsync()
    {
        const long gb = 1L << 30;
        var started = T.AddDays(-20);
        SqlIndexInfo Ix(string table, int id, string? name, string type, long seeks, long updates) => new("dbo", table, id, name, type, id == 1, id == 1, false, null,
            id == 0 ? "" : "Code", null, 500_000, 200_000, seeks, 0, 0, updates, T, T);
        BatchItem Disk(DateTime at, long free) => Item(0, BatchKinds.PerfDiskSpace, new DiskSpacePayload(at, [new("E:", "Data", "NTFS", 1000 * gb, free * gb)]),
            ContractsJsonContext.Default.DiskSpacePayload);
        BatchItem[] items =
        [
            Item(0, BatchKinds.HostSnapshot, Host(T), ContractsJsonContext.Default.HostSnapshotPayload),
            Metrics(0, Point(MetricNames.CpuTotalPct, null, T.AddMinutes(-5), 10)),
            Disk(T.AddDays(-10), 250), Disk(T.AddDays(-5), 200), Disk(T.AddMinutes(-1), 150),
            Item(0, BatchKinds.SqlConfig, new SqlConfigPayload("SQL1", T, "SRV", "16.0.4150.1", "RTM", null, "Standard", 16, started, 8, 16L << 20, null, false, false,
                [new("max server memory (MB)", 8192, 8192)],
                [new(5, "Shop", "ONLINE", "FULL", 160, false, false, false, false, "CHECKSUM", "OFF", started, [])], 4), ContractsJsonContext.Default.SqlConfigPayload),
            Item(0, BatchKinds.SqlMemory, new SqlMemoryPayload("SQL1", T, 8192, 0, 4L << 20, 8L << 20, null, null, false, 16L << 20, 8L << 20, null, []),
                ContractsJsonContext.Default.SqlMemoryPayload),
            Item(0, BatchKinds.SqlIndexes, new SqlIndexesPayload("SQL1", "Shop", T, started,
                [Ix("Parcels", 0, null, "HEAP", 0, 0), Ix("Parcels", 2, "IX_Parcels_Code", "NONCLUSTERED", 9000, 100), Ix("Parcels", 3, "IX_Parcels_Old", "NONCLUSTERED", 0, 400_000)],
                []), ContractsJsonContext.Default.SqlIndexesPayload),
            Item(0, BatchKinds.SqlFragmentation, new SqlFragmentationPayload("SQL1", "Shop", T, [new("dbo", "Parcels", 0, null, 1, "DETAILED", 0, 25_000, 500_000, 150_000)]),
                ContractsJsonContext.Default.SqlFragmentationPayload),
        ];
        return _store.IngestPageAsync(LocalAgent.Id, Page([.. items.Select((b, i) => b with { Cursor = i + 1 })]), T, _ct);
    }

    [Fact]
    public async Task DiskUnusedIndexForwardedHeapAndQueryStore_AreFound()
    {
        await LoadAsync();
        await using var services = Services();

        var report = await services.GetRequiredService<HealthCheckRunner>().RunAsync(T.AddDays(-14), T, "manual", _ct);

        Finding One(string rule) => report.Findings.Should().ContainSingle(f => f.Rule == rule, rule).Subject;
        One("disk-filling").Severity.Should().Be(Severity.High, "E: is full in about 15 days");
        One("sql-unused-index").Script.Should().Contain("DROP INDEX [IX_Parcels_Old]").And.Contain("To recreate it").And.NotContain("IX_Parcels_Code");
        string.Join('\n', One("sql-heap-forwarded").Evidence).Should().Contain("30.0% forwarded");
        One("sql-query-store-off").Script.Should().Contain("QUERY_STORE");
    }

    [Fact]
    public async Task AFindingMarkedAsExpected_MovesToIgnored_UntilItsNoteIsRemoved()
    {
        await LoadAsync();
        await using var services = Services();
        var runner = services.GetRequiredService<HealthCheckRunner>();
        var disk = (await runner.RunAsync(T.AddDays(-14), T, "manual", _ct)).Findings.Single(f => f.Rule == "disk-filling");

        await _store.SaveServerNoteAsync(new ServerNote(disk.Key, disk.Title, "archive runs next week", T), _ct);
        var noted = await runner.RunAsync(T.AddDays(-7), T, "manual", _ct);
        noted.Findings.Should().NotContain(f => f.Key == disk.Key);
        noted.Ignored.Single().Note.Should().Be("archive runs next week");

        await _store.DeleteServerNoteAsync(disk.Key, _ct);
        (await runner.RunAsync(T.AddDays(-14), T, "manual", _ct)).Findings.Should().Contain(f => f.Key == disk.Key);
    }

    [Fact]
    public async Task OnlyTheLast50Reports_AreKept()
    {
        await using var services = Services();
        var report = await services.GetRequiredService<HealthCheckRunner>().RunAsync(T.AddDays(-1), T, "manual", _ct);
        for (var i = 1; i <= 55; i++)
        {
            await _store.SaveHealthReportAsync(report with { Id = $"r{i:00}", CreatedUtc = T.AddMinutes(i) }, _ct);
        }

        var list = await _store.ListHealthReportsAsync(_ct);
        list.Should().HaveCount(DuckDbStore.KeepReports);
        list[0].Id.Should().Be("r55");
        (await _store.GetHealthReportAsync(report.Id, _ct)).Should().BeNull();
    }

    [Fact]
    public async Task TheDailyRun_IsOffByDefault_AndRunsOncePerDay()
    {
        await using (var off = Services())
        {
            (await off.GetRequiredService<HealthScheduler>().TickAsync(_ct)).Should().BeFalse();
        }

        await using var services = Services(o => (o.Health.DailyRun, o.Health.DailyAt) = (true, TimeOnly.MinValue));
        var scheduler = services.GetRequiredService<HealthScheduler>();
        (await scheduler.TickAsync(_ct)).Should().BeTrue();
        (await scheduler.TickAsync(_ct)).Should().BeFalse("it ran today");
        _clock.Advance(TimeSpan.FromDays(1));
        (await scheduler.TickAsync(_ct)).Should().BeTrue();
        (await _store.ListHealthReportsAsync(_ct)).Should().OnlyContain(r => r.Trigger == HealthScheduler.Trigger).And.HaveCount(2);
    }

    [Fact]
    public void SavedSettings_AreReadBackByTheConfiguration_AndKeepOtherSections()
    {
        WriteServerJson(_dir.Path, NewAgent());
        var writer = new HealthSettingsWriter(new ServerDataDirectory(_dir.Path));

        writer.Save(new HealthSettings { CpuBurstPct = 0 }).Should().NotBeEmpty("invalid settings are not written");
        writer.Save(new HealthSettings { BusinessDays = "Mon-Sat", BusinessStart = new(7, 30), CpuBurstPct = 55, DailyRun = true }).Should().BeEmpty();

        var read = new ConfigurationBuilder().AddJsonFile(writer.FilePath).Build().GetSection(ServerOptions.SectionName).Get<ServerOptions>()!;
        (read.Health.BusinessDays, read.Health.BusinessStart, read.Health.CpuBurstPct, read.Health.DailyRun).Should().Be(("Mon-Sat", new TimeOnly(7, 30), 55, true));
        read.Agent.Url.Should().Be("https://127.0.0.1:7444");
    }
}
