using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SysLense.Core.HealthCheck;
using SysLense.Server.Configuration;
using SysLense.Server.HealthCheck;
using SysLense.Server.Storage;
using SysLense.Server.Tests.Support;
using SysLense.Server.Toolbox;
using static SysLense.Server.Tests.Support.TestData;

namespace SysLense.Server.Tests.HealthCheck;

/// <summary>The health check on the synthetic reference scenario (SPEC §11.1).</summary>
[Collection(nameof(ReferenceScenarioTests))]
[CollectionDefinition(nameof(ReferenceScenarioTests), DisableParallelization = true)]
public sealed class ReferenceScenarioTests
{
    private static readonly Lazy<Task<HealthReport>> s_variant1 = new(() => RunAsync(1));
    private static readonly Lazy<Task<HealthReport>> s_variant2 = new(() => RunAsync(2));

    internal static async Task<HealthReport> RunAsync(int variant)
    {
        using var dir = new TempDirectory();
        var store = Store(dir);
        await using var _ = store.ConfigureAwait(false);
        await ReferenceScenario.LoadAsync(store, variant, CancellationToken.None);
        var services = new ServiceCollection().AddLogging().AddSingleton(store).AddSingleton<TimeProvider>(Clock(ReferenceScenario.End))
            .AddSingleton<IOptionsMonitor<ServerOptions>>(Options()).AddToolbox().AddSingleton<HealthCheckRunner>().BuildServiceProvider();
        await using var __ = services.ConfigureAwait(false);
        return await services.GetRequiredService<HealthCheckRunner>()
            .RunAsync(ReferenceScenario.Start, ReferenceScenario.End, "manual", CancellationToken.None);
    }

    private static Finding One(HealthReport r, string rule, string contains = "") =>
        r.Findings.Should().ContainSingle(f => f.Rule == rule && f.Title.Contains(contains), $"{rule} must be found once").Subject;

    private static string Text(Finding f) => string.Join("\n", [f.Title, .. f.Evidence, f.Action, .. f.Steps, f.Script ?? string.Empty]);

    [Fact]
    public async Task Item01_MaxMemory_Overcommit_AndOnePageLifeDrop()
    {
        var r = await s_variant1.Value;
        Text(One(r, "sql-max-memory")).Should().Contain("not set").And.Contain("26.0 GB of 32.0 GB");
        Text(One(r, "memory-pressure")).Should().Contain("overcommitted");
        Text(One(r, "sql-page-life-drop")).Should().Contain("Fri 2026-11-27 01:20").And.Contain("Nightly index maintenance");
        r.Moments.Should().ContainSingle(m => m.Kind == MomentKinds.PageLifeDrop);
    }

    [Fact]
    public async Task Item02_TheBurst_IsLinkedToTheRequestStorm()
    {
        var r = await s_variant1.Value;
        var burst = r.Moments.Should().ContainSingle(m => m.Kind == MomentKinds.CpuBurst).Subject;
        (burst.FromUtc, burst.ToUtc).Should().Be((ReferenceScenario.BurstStart, ReferenceScenario.BurstStart.AddMinutes(ReferenceScenario.BurstMinutes)));
        burst.Running[0].Text.Should().Contain(ReferenceScenario.StormClient).And.Contain("/reports/detail 1,001 times").And.Contain("rising from");
        Text(One(r, "cpu-burst")).Should().Contain("13 min").And.Contain(ReferenceScenario.StormClient);
        Text(One(r, "iis-request-storm")).Should().Contain("1,001").And.Contain("/reports/detail");
    }

    [Fact]
    public async Task Item03_TheTwoSyncUrls_AreCalledTogether_OneFiveTimesSlower() =>
        One(await s_variant1.Value, "iis-called-together").Title.Should().Contain("/api/sync/v1").And.Contain("/api/sync/v2").And.Contain("5×");

    [Fact]
    public async Task Item04_TheScanner() =>
        Text(One(await s_variant1.Value, "iis-scanner")).Should().Contain(ReferenceScenario.Scanner).And.Contain("2,000 not found (100%)").And.Contain("/backup.zip");

    [Fact]
    public async Task Item05_TenantCsFullBackup_RunsWithMaintenance() =>
        Text(One(await s_variant1.Value, "sql-full-backup-with-maintenance")).Should().Contain("TenantC").And.Contain("1.0 GB").And.Contain("30.0 MB")
            .And.NotContain("TenantA");

    [Fact]
    public async Task Item06_Maintenance_BothVariants()
    {
        Text(One(await s_variant1.Value, "sql-maintenance-too-much")).Should().Contain("840 index rebuilds").And.NotContain("reorganising");
        Text(One(await s_variant2.Value, "sql-maintenance-too-much")).Should().Contain("42.0 min a night reorganising").And.Contain("10.0% fragmented")
            .And.NotContain("index rebuilds");
    }

    [Fact]
    public async Task Item07_CreateTheIndexInTenantC_AndRenameTheOthers_NeverDrop()
    {
        var r = await s_variant1.Value;
        One(r, "sql-sibling-index").Script.Should().Contain("USE [TenantC]").And.Contain("CREATE NONCLUSTERED INDEX").And.NotContain("[TenantA]");
        One(r, "sql-temp-named-index").Script.Should().Contain("USE [TenantA]").And.Contain("USE [TenantB]").And.Contain("sp_rename").And.NotContain("DROP");
        r.Findings.Should().NotContain(f => f.Script != null && f.Script.Contains("DROP INDEX"));
    }

    [Fact]
    public async Task Item08_NoForwardedRecords_NoHeapFinding() =>
        (await s_variant1.Value).Findings.Should().NotContain(f => f.Rule == "sql-heap-forwarded");

    [Fact]
    public async Task Item09_TheFailingJob_AndTheShortHistory()
    {
        var r = await s_variant1.Value;
        Text(One(r, "sql-job-failing")).Should().Contain("Nightly recalculation").And.Contain("4 of 4 runs failed");
        One(r, "sql-job-history-short").Title.Should().Contain("3 days");
    }

    [Fact]
    public async Task Item10_BackupTool_RunsIntoBusinessHours_WhileMemoryRises()
    {
        var r = await s_variant1.Value;
        Text(One(r, "job-business-hours")).Should().Contain("BackupTool").And.Contain("01:00–09:30").And.Contain("RAM used averaged");
        r.Moments.Where(m => m.Kind == MomentKinds.MemoryPressure).Should().NotBeEmpty()
            .And.OnlyContain(m => m.Running.Any(i => i.Text.Contains("BackupTool", StringComparison.Ordinal) && i.Text.Contains("–09:30", StringComparison.Ordinal)), "the run ended, so it is not shown as still running");
    }

    [Fact]
    public async Task Item11_EndOfSupport_AndMissingByteFields()
    {
        var r = await s_variant1.Value;
        One(r, "end-of-support", "Windows Server 2016").Title.Should().Contain("2027-01-12");
        One(r, "iis-log-fields").Title.Should().Contain("intranet.example.org").And.Contain("sc-bytes");
    }

    [Fact]
    public async Task Item12_Sizing()
    {
        var r = await s_variant1.Value;
        var cpu = r.Resources.Rows.Single(x => x.Name == "CPU");
        cpu.Avg.Should().BeApproximately(7, 1);
        cpu.P95.Should().BeApproximately(20, 2);
        cpu.Peak.Should().Be(90);
        (r.Resources.Transfer!.TotalBytes / Math.Pow(1024, 3)).Should().BeApproximately(196, 2);
        (r.Resources.Transfer.WebBytes!.Value / Math.Pow(1024, 3)).Should().BeApproximately(31, 2);

        r.Sizing.Cpu!.Recommendation.Should().Be("6–8 vCPU");
        r.Sizing.Ram!.Recommendation.Should().Be("32 GB RAM");
        r.Sizing.Disk!.Recommendation.Should().Be("2 TB SSD/NVMe");
        r.Sizing.Disk.Reason.Should().Contain("1.15 TB used").And.Contain("300 GB a year");
        r.Sizing.Bandwidth!.Recommendation.Should().Be("300 GB+ a month");
    }

    [Fact]
    public async Task Item13_CopyForAi_AndTheAnonymisedExport_ContainNoNamesOrAddresses()
    {
        string[] secrets =
        [
            ReferenceScenario.Server, .. ReferenceScenario.Databases, .. ReferenceScenario.Sites, "Orders", "Customers", "Documents", "AuditLog", "ReportLines",
            "192.0.2.", "198.51.100.", "203.0.113.",
        ];
        foreach (var r in new[] { await s_variant1.Value, await s_variant2.Value })
        {
            var ai = AiSummary.Build(r);
            ai.Should().StartWith(AiSummary.Question).And.Contain("server-1").And.Contain("probed the web server", "ordinary words stay readable");
            var html = ReportHtml.Document(Anonymiser.Anonymise(r));
            foreach (var s in secrets)
            {
                ai.Should().NotContainEquivalentOf(s);
                html.Should().NotContainEquivalentOf(s);
            }
        }
    }

    [Fact]
    public async Task EveryRuleRan_AndTheReportSurvivesStorage()
    {
        var r = await s_variant1.Value;
        r.Coverage.Notes.Should().NotContain(n => n.Contains("rule", StringComparison.OrdinalIgnoreCase) && n.Contains("fail", StringComparison.OrdinalIgnoreCase));
        ReportJson.Serialize(ReportJson.Deserialize(ReportJson.Serialize(r))).Should().Be(ReportJson.Serialize(r));
        ReportHtml.Document(r).Should().NotContain("<script").And.NotContain("src=").And.NotContain("http-equiv");
    }
}
