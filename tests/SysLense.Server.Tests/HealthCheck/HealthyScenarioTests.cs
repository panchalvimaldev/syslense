using System.Globalization;
using DuckDB.NET.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SysLense.Contracts;
using SysLense.Contracts.Api;
using SysLense.Contracts.Payloads;
using SysLense.Core.HealthCheck;
using SysLense.Server.Agents;
using SysLense.Server.Configuration;
using SysLense.Server.HealthCheck;
using SysLense.Server.Tests.Support;
using SysLense.Server.Toolbox;
using static SysLense.Server.Tests.Support.TestData;

namespace SysLense.Server.Tests.HealthCheck;

/// <summary>
/// Generalisation (SPEC §11.2): another kind of server (16 cores, one database, no SQL Agent jobs, Serilog JSON logs) that is
/// healthy except for one slow query. The report must be short and correct: that query and nothing else.
/// </summary>
public sealed class HealthyScenarioTests
{
    private static readonly DateTime s_end = new(2026, 11, 30, 6, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime s_start = s_end.AddDays(-14);
    private const string Instance = "HELPDESK-SQL";

    [Fact]
    public async Task AHealthyServer_WithOneSlowQuery_GetsExactlyThatFinding()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDirectory();
        using var store = Store(dir);
        await store.IngestPageAsync(LocalAgent.Id, Page([.. Snapshots().Select((b, i) => b with { Cursor = i + 1 })]), s_end, ct);
        await using (var conn = new DuckDBConnection($"Data Source={store.DatabasePath}"))
        {
            await conn.OpenAsync(ct);
            foreach (var sql in BulkSql())
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                await cmd.ExecuteNonQueryAsync(ct);
            }
        }

        await using var services = new ServiceCollection().AddLogging().AddSingleton(store).AddSingleton<TimeProvider>(Clock(s_end))
            .AddSingleton<IOptionsMonitor<ServerOptions>>(Options()).AddToolbox().AddSingleton<HealthCheckRunner>().BuildServiceProvider();

        var report = await services.GetRequiredService<HealthCheckRunner>().RunAsync(s_start, s_end, "manual", ct);

        report.Findings.Select(f => f.Rule + ": " + f.Title).Should().ContainSingle("a healthy server gets no false alarms").Which.Should().StartWith("sql-slow-query");
        string.Join("\n", report.Findings[0].Evidence).Should().Contain("dbo.Tickets");
        report.Moments.Should().BeEmpty();
        report.Summary.State.Should().NotBe(OverallState.NeedsAttention);
        report.Server.LogicalCpus.Should().Be(16);
        AiSummary.Build(report).Should().NotContainEquivalentOf("helpdesk").And.NotContainEquivalentOf("Tickets");
    }

    private static IEnumerable<BatchItem> Snapshots()
    {
        yield return Item(0, BatchKinds.HostSnapshot, new HostSnapshotPayload(s_end, "HELPDESK01", "Windows Server 2022 Standard", "10.0.20348", 20348, 2700, "21H2",
            "Virtual CPU", 16, 64L << 30, s_start.AddDays(-10), 24 * 86400, "UTC", 0, "1.0.0"), ContractsJsonContext.Default.HostSnapshotPayload);
        string[] fields = ["date", "time", "s-ip", "cs-method", "cs-uri-stem", "cs-uri-query", "c-ip", "cs(User-Agent)", "sc-status", "sc-substatus",
            "sc-win32-status", "sc-bytes", "cs-bytes", "time-taken"];
        yield return Item(0, BatchKinds.IisSites, new IisSitesPayload(s_end, true,
            [new(1, "helpdesk.example.org", @"C:\logs\W3SVC1", "W3C", true, fields, fields, [], null, s_end, 0, 100_000, 0, null,
                [new("https", "*:443:helpdesk.example.org")], new IisRequestFiltering(true, [], []))], null), ContractsJsonContext.Default.IisSitesPayload);
        yield return Item(0, BatchKinds.SqlMemory, new SqlMemoryPayload(Instance, s_end, 40_960, 0, 30L << 20, 40L << 20, 30L << 20, null, false, 64L << 20,
            20L << 20, "Available physical memory is high", []), ContractsJsonContext.Default.SqlMemoryPayload);
        yield return Item(0, BatchKinds.SqlConfig, new SqlConfigPayload(Instance, s_end, "HELPDESK01", "16.0.4150.1", "RTM", "CU15", "Standard Edition (64-bit)", 16,
            s_start.AddDays(-10), 16, 64L << 20, "Latin1_General_CI_AS", false, false,
            [new("max server memory (MB)", 40_960, 40_960), new("max degree of parallelism", 8, 8), new("cost threshold for parallelism", 50, 50)],
            [new(5, "Helpdesk", "ONLINE", "FULL", 160, false, false, false, false, "CHECKSUM", "READ_WRITE", s_start.AddYears(-1),
                [new("Helpdesk", "ROWS", @"E:\Helpdesk.mdf", 20_480, null, 256, null), new("Helpdesk_log", "LOG", @"F:\Helpdesk_log.ldf", 2_048, null, 256, null)])],
            8), ContractsJsonContext.Default.SqlConfigPayload);
        yield return Item(0, BatchKinds.SqlJobs, new SqlJobsPayload(Instance, s_end, null, 0, []), ContractsJsonContext.Default.SqlJobsPayload);

        SqlIndexInfo Pk(string table, long rows) => new("dbo", table, 1, "PK_" + table, "CLUSTERED", true, true, false, null, table + "Id", null, rows, rows / 2,
            500_000, 20, 0, 60_000, s_end, s_end);
        yield return Item(0, BatchKinds.SqlIndexes, new SqlIndexesPayload(Instance, "Helpdesk", s_end, s_start.AddDays(-10),
            [Pk("Tickets", 1_000_000), Pk("Agents", 500)], []), ContractsJsonContext.Default.SqlIndexesPayload);
        for (var day = s_start; day < s_end; day = day.AddDays(1))
        {
            yield return Item(0, BatchKinds.SqlBackups, new SqlBackupsPayload(Instance,
                [new(day.DayOfYear, "Helpdesk", "Full", day.AddHours(20), day.AddHours(20).AddMinutes(8), 20L << 30, 5L << 30, false, false, "Disk", "FULL")]),
                ContractsJsonContext.Default.SqlBackupsPayload);
            yield return Item(0, BatchKinds.SqlQueries, new SqlQueriesPayload(Instance, day, day.AddHours(1), SqlQuerySources.QueryStore,
            [
                new("Helpdesk", "0x1", "0xP1", "SELECT * FROM dbo.Tickets WHERE Body LIKE @p1", null, 200, 200 * 900.0, 200 * 4_200.0, 9_000, 200 * 60_000L, 0, 0, 1),
                new("Helpdesk", "0x2", "0xP2", "SELECT Name FROM dbo.Agents WHERE AgentId = @p1", null, 50_000, 50_000 * 0.1, 50_000 * 0.2, 12, 100_000, 0, 0, 2),
            ]), ContractsJsonContext.Default.SqlQueriesPayload);
        }

        yield return Item(0, BatchKinds.AppLogSources, new AppLogSourcesPayload(s_end,
            [new("helpdesk", @"C:\logs\helpdesk", "*.json", "json", "Serilog", 14, 1, s_end, 0, 90_000, 0, null)]), ContractsJsonContext.Default.AppLogSourcesPayload);
        yield return Item(0, BatchKinds.AppLogEntries, new AppLogEntriesPayload(
            [new("helpdesk", s_end.AddHours(-5), "Warning", "Mail server answered slowly", null, null, null, null, null, null, "helpdesk.json", 1)]),
            ContractsJsonContext.Default.AppLogEntriesPayload);
    }

    private static IEnumerable<string> BulkSql()
    {
        var start = string.Create(CultureInfo.InvariantCulture, $"TIMESTAMP '{s_start:yyyy-MM-dd HH:mm:ss}'");
        foreach (var (metric, instance, value) in new[]
        {
            (MetricNames.CpuTotalPct, "", "8 + m % 12"), (MetricNames.MemAvailableBytes, "", "(22 + m % 3) * 1073741824.0"),
            (MetricNames.MemCommittedBytes, "", "45 * 1073741824.0"), (MetricNames.MemCommitLimitBytes, "", "80 * 1073741824.0"),
            (MetricNames.DiskReadLatencyMs, "_Total", "1.0 + m % 3"), (MetricNames.DiskWriteLatencyMs, "_Total", "1.5"),
            (MetricNames.NetBytesInPerSec, "nic", "20000.0"), (MetricNames.NetBytesOutPerSec, "nic", "90000.0"),
            (MetricNames.SqlPageLifeExpectancyS, Instance, "9000 + m % 500"), (MetricNames.SqlTotalServerMemoryBytes, Instance, "30 * 1073741824.0"),
            (MetricNames.SqlTargetServerMemoryBytes, Instance, "40 * 1073741824.0"),
        })
        {
            yield return $"INSERT INTO metrics SELECT 'local', '{metric}', '{instance}', {start} + to_minutes(m), v, v, v, 4, NULL FROM (SELECT m, ({value})::DOUBLE AS v FROM range(20160) r(m));";
        }

        yield return $"INSERT INTO disk_space SELECT 'local', {start} + to_hours(h), 'E:', 'Data', 'NTFS', 536870912000, 400000000000 - h * 1000000 FROM range(337) r(h);";

        // One steady page and four steady clients.
        yield return $"""
            INSERT INTO iis_requests SELECT 'local', 1, CASE WHEN u = 0 THEN '*' ELSE 'GET' END, CASE WHEN u = 0 THEN NULL ELSE '/tickets' END, {start} + to_minutes(m),
                   c, c, 0, 0, 0, 90, 200, 700, c * 90, c * 9000, c * 900 FROM (SELECT m, u, (10 + m % 9)::INTEGER AS c FROM range(20160) r(m), range(2) t(u));
            """;
        yield return $$"""
            INSERT INTO iis_clients SELECT 'local', 1, '192.0.2.' || (20 + k)::VARCHAR, {{start}} + to_minutes(m), 3, 0, 0, 0, 270, 700, 27000, 1,
                   '[{"url":"/tickets","count":3}]', 'Mozilla/5.0' FROM range(20160) r(m), range(4) c(k);
            """;
    }
}
