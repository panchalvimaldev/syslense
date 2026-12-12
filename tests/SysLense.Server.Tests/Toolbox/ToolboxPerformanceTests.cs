using System.Diagnostics;
using System.Globalization;
using DuckDB.NET.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SysLense.Contracts;
using SysLense.Core.Toolbox;
using SysLense.Server.Agents;
using SysLense.Server.Configuration;
using SysLense.Server.Storage;
using SysLense.Server.Tests.Storage;
using SysLense.Server.Tests.Support;
using SysLense.Server.Toolbox;
using static SysLense.Server.Tests.Support.TestData;

namespace SysLense.Server.Tests.Toolbox;

/// <summary>
/// The heaviest checks over a full retention period (45 days): about 5 million IIS request rows, 1.3 million client
/// rows and per-minute (60 s) counters, in a store with the App's default memory limit. Each must finish within 30 s.
/// </summary>
[Trait("Category", "Performance")]
[Collection(nameof(ToolboxPerformanceTests))]
[CollectionDefinition(nameof(ToolboxPerformanceTests), DisableParallelization = true)]
public sealed class ToolboxPerformanceTests : IDisposable
{
    private const int Days = 45;
    private const int Minutes = Days * 24 * 60;
    private const int RowsPerMinute = 77; // 2 site totals + 75 URLs.
    private const int ClientsPerMinute = 20;
    private static readonly DateTime T = SqlStoreTests.T0;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private readonly TempDirectory _dir = new();
    private readonly DuckDbStore _store;
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    public ToolboxPerformanceTests() => _store = new DuckDbStore(_dir.File("perf.duckdb"), new StorageOptions().MemoryLimitMb);

    public void Dispose()
    {
        _store.Dispose();
        _dir.Dispose();
    }

    [Fact]
    public async Task HeavyChecks_Over45Days_FinishWithin30Seconds()
    {
        var load = Stopwatch.StartNew();
        await LoadAsync();
        load.Stop();
        var iisRows = await _store.CountAsync("iis_requests", LocalAgent.Id, _ct);
        iisRows.Should().Be((long)Minutes * RowsPerMinute);
        var metricRows = await _store.CountAsync("metrics", LocalAgent.Id, _ct);

        var services = new ServiceCollection().AddSingleton(_store).AddSingleton<TimeProvider>(Clock(T))
            .AddSingleton<IOptionsMonitor<ServerOptions>>(Options()).AddToolbox().BuildServiceProvider();
        await using var _ = services;
        var runner = services.GetRequiredService<ToolboxRunner>();
        var window = new CheckRequest(T.AddDays(-Days), T);

        var report = new List<string>
        {
            string.Create(CultureInfo.InvariantCulture,
                $"Data: {iisRows:N0} IIS request rows, {(long)Minutes * ClientsPerMinute:N0} IIS client rows, {metricRows:N0} metric rows over {Days} days (loaded in {load.Elapsed.TotalSeconds:0.0} s)."),
        };
        foreach (var (check, request) in new[]
        {
            ("iis_traffic", window),
            ("iis_requests_window", window),
            ("find_spikes", window with { Metric = "cpu" }),
            ("find_spikes", window with { Metric = "network" }),
            ("resource_summary", window),
            ("iis_scanners", window),
        })
        {
            var watch = Stopwatch.StartNew();
            var result = await runner.RunAsync(check, request, _ct);
            watch.Stop();

            result.Available.Should().BeTrue($"{check}: {result.Reason}");
            watch.Elapsed.Should().BeLessThan(Limit, check);
            report.Add(string.Create(CultureInfo.InvariantCulture, $"{check}{(request.Metric is { } m ? $" ({m})" : "")}: {watch.Elapsed.TotalSeconds:0.00} s"));
        }

        foreach (var line in report)
        {
            TestContext.Current.TestOutputHelper?.WriteLine(line);
        }
    }

    /// <summary>Synthetic data written straight into the store's tables (ingesting 5 million rows as JSON would only test JSON).</summary>
    private async Task LoadAsync()
    {
        // Small snapshots through the normal ingest: host, SQL Server configuration and memory, IIS sites.
        await _store.IngestPageAsync(LocalAgent.Id, Page(
        [
            Item(1, BatchKinds.HostSnapshot, Host(T), ContractsJsonContext.Default.HostSnapshotPayload),
            .. SqlStoreTests.AllKinds(T).Where(b => b.Kind is BatchKinds.SqlConfig or BatchKinds.SqlMemory).Select((b, i) => b with { Cursor = i + 2 }),
        ]), T, _ct);

        // A second connection to the same file shares the store's database instance (same process).
        await using var conn = new DuckDBConnection($"Data Source={_store.DatabasePath}");
        await conn.OpenAsync(_ct);
        var start = string.Create(CultureInfo.InvariantCulture, $"TIMESTAMP '{T.AddDays(-Days):yyyy-MM-dd HH:mm:ss}'");

        await ExecAsync(conn, $$"""
            INSERT INTO iis_requests
            SELECT 'local', CASE WHEN u < 2 THEN u + 1 ELSE 1 END, CASE WHEN u < 2 THEN '*' ELSE 'GET' END,
                   CASE WHEN u < 2 THEN NULL ELSE '/api/resource' || (u - 2)::VARCHAR || '/{id}' END,
                   {{start}} + to_minutes(m), c, c - c // 20, 0, c // 20, c // 100, 50.0, 120.0, 400.0 + c, c * 50.0, c * 2000, c * 300
            FROM (SELECT m, u, (10 + (m * 7 + u * 13) % 290)::INTEGER AS c FROM range({{Minutes}}) a(m), range({{RowsPerMinute}}) b(u));
            """);
        await ExecAsync(conn, $$"""
            INSERT INTO iis_clients
            SELECT 'local', 1, '198.51.100.' || (k + 1)::VARCHAR, {{start}} + to_minutes(m), c, c // 10, c // 12, 0, c * 40.0, 900.0, c * 1500,
                   5, '[{"url":"/api/resource1/{id}","count":' || (c // 2)::VARCHAR || '}]', 'Mozilla/5.0'
            FROM (SELECT m, k, (5 + (m * 11 + k * 17) % 120)::INTEGER AS c FROM range({{Minutes}}) a(m), range({{ClientsPerMinute}}) b(k));
            """);

        var metrics = new (string Metric, string Instance, string Value)[]
        {
            (MetricNames.CpuTotalPct, "", "20 + (m % 600) / 10.0"),
            (MetricNames.MemAvailableBytes, "", "(4 + (m % 97) / 20.0) * 1073741824"),
            (MetricNames.MemCommittedBytes, "", "9 * 1073741824.0"),
            (MetricNames.DiskReadsPerSec, "_Total", "100 + m % 50"),
            (MetricNames.DiskWritesPerSec, "_Total", "60 + m % 40"),
            (MetricNames.DiskReadBytesPerSec, "_Total", "2e6 + (m % 13) * 1e5"),
            (MetricNames.DiskWriteBytesPerSec, "_Total", "1e6 + (m % 7) * 1e5"),
            (MetricNames.DiskReadLatencyMs, "_Total", "2 + (m % 1440 = 0)::INTEGER * 40"),
            (MetricNames.DiskWriteLatencyMs, "_Total", "3.0"),
            (MetricNames.NetBytesInPerSec, "eth0", "1e6 + (m % 60) * 1e4"),
            (MetricNames.NetBytesOutPerSec, "eth0", "3e6 + (m % 60) * 2e4"),
            (MetricNames.SqlPageLifeExpectancyS, "SQL1", "3000 - (m % 1440 < 10)::INTEGER * 2700"),
            (MetricNames.SqlTotalServerMemoryBytes, "SQL1", "4 * 1073741824.0"),
            (MetricNames.SqlTargetServerMemoryBytes, "SQL1", "6 * 1073741824.0"),
        };
        foreach (var (metric, instance, value) in metrics)
        {
            await ExecAsync(conn, $"""
                INSERT INTO metrics
                SELECT 'local', '{metric}', '{instance}', {start} + to_minutes(m), v, v * 0.9, v * 1.1, 4, NULL
                FROM (SELECT m, ({value})::DOUBLE AS v FROM range({Minutes}) a(m));
                """);
        }

        await ExecAsync(conn, $"""
            INSERT INTO disk_space
            SELECT 'local', {start} + to_hours(h), 'C:', 'System', 'NTFS', 200 * 1073741824::BIGINT, (120 * 1073741824::BIGINT - h * 10485760)::BIGINT
            FROM range({Days * 24}) a(h);
            """);
    }

    private async Task ExecAsync(DuckDBConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(_ct);
    }
}
