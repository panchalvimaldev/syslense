using System.Globalization;
using DuckDB.NET.Data;
using SysLense.Contracts;
using SysLense.Contracts.Api;
using SysLense.Contracts.Payloads;
using SysLense.Server.Agents;
using SysLense.Server.Storage;
using static SysLense.Server.Tests.Support.TestData;

namespace SysLense.Server.Tests.HealthCheck;

/// <summary>
/// The synthetic reference scenario of SPEC §11.1 (see tests/fixtures/reference-scenario/README.md): 14 days on one
/// server with 8 logical CPUs and 32 GB RAM, Windows Server 2016, three IIS sites and three SQL Server databases with
/// the same schema. All names are made up; IP addresses are from the documentation ranges only.
/// Counters and IIS rows are written straight into the store's tables; snapshots go through the normal ingest.
/// </summary>
internal static class ReferenceScenario
{
    /// <summary>The end of the data (and "now"): Monday 2026-11-30 06:00 UTC. The server's time zone is UTC.</summary>
    public static readonly DateTime End = new(2026, 11, 30, 6, 0, 0, DateTimeKind.Utc);

    public const int Days = 14;
    public static readonly DateTime Start = End.AddDays(-Days);

    public const string Server = "TENANTSRV01";
    public const string Instance = "TENANTSRV01";
    public static readonly string[] Databases = ["TenantA", "TenantB", "TenantC"];
    public static readonly string[] Sites = ["tenanta.example.org", "tenantb.example.org", "intranet.example.org"];
    public const string StormClient = "198.51.100.23";
    public const string SyncClient = "192.0.2.50";
    public const string Scanner = "203.0.113.77";
    public const string BackupTool = "BackupTool";

    /// <summary>Wednesday 10:05–10:18: the CPU burst and the request storm on /reports/detail.</summary>
    public static readonly DateTime BurstStart = new(2026, 11, 25, 10, 5, 0, DateTimeKind.Utc);
    public const int BurstMinutes = 13;

    /// <summary>Saturday 03:00–03:25: the scanner.</summary>
    public static readonly DateTime ScanStart = new(2026, 11, 21, 3, 0, 0, DateTimeKind.Utc);

    /// <summary>Friday 01:20: the one sharp page life drop (TenantC's full backup and the index maintenance).</summary>
    public static readonly DateTime PleDrop = new(2026, 11, 27, 1, 20, 0, DateTimeKind.Utc);

    private const double Gib = 1024d * 1024 * 1024;
    private const string G = "1073741824.0";
    private const long RamBytes = 32L << 30;

    public static async Task LoadAsync(DuckDbStore store, int maintenanceVariant, CancellationToken ct)
    {
        var cursor = 0L;
        var items = Snapshots(maintenanceVariant).Select(i => i with { Cursor = ++cursor }).ToList();
        foreach (var chunk in items.Chunk(200))
        {
            await store.IngestPageAsync(LocalAgent.Id, Page(chunk), End, ct);
        }

        await using var conn = new DuckDBConnection($"Data Source={store.DatabasePath}");
        await conn.OpenAsync(ct);
        foreach (var sql in BulkSql())
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    // ------------------------------------------------------------------ counters and IIS (bulk)

    private static string Ts(DateTime t) => string.Create(CultureInfo.InvariantCulture, $"TIMESTAMP '{t:yyyy-MM-dd HH:mm:ss}'");

    private static string Minutes => string.Create(CultureInfo.InvariantCulture, $"""
        (SELECT m, ts, hour(ts) AS h, isodow(ts) AS dow, (isodow(ts) <= 5 AND hour(ts) BETWEEN 8 AND 17) AS biz,
                datediff('minute', date_trunc('day', ts) + INTERVAL 1 HOUR, ts) AS since1
         FROM (SELECT m, {Ts(Start)} + to_minutes(m) AS ts FROM range({Days * 1440}) r(m)))
        """);

    private static IEnumerable<string> BulkSql()
    {
        var burst = $"(ts >= {Ts(BurstStart)} AND ts < {Ts(BurstStart.AddMinutes(BurstMinutes))})";
        var scan = $"(ts >= {Ts(ScanStart)} AND ts < {Ts(ScanStart.AddMinutes(25))})";
        var pleDrop = $"(ts >= {Ts(PleDrop)} AND ts < {Ts(PleDrop.AddMinutes(30))})";
        var backupRun = "(since1 BETWEEN 0 AND 509)"; // BackupTool 01:00–09:30 every night.

        var metrics = new (string Metric, string Instance, string Value)[]
        {
            // ~7% average, ~20% busy (95th percentile), 13 minutes at ~70% with a 90% peak.
            (MetricNames.CpuTotalPct, "", $"CASE WHEN {burst} THEN CASE WHEN ts = {Ts(BurstStart.AddMinutes(7))} THEN 90 ELSE 66 + m % 5 END WHEN biz THEN 12 + (m * 37 % 100) / 12.5 ELSE 2 + (m * 13 % 100) / 33.0 END"),
            // ~27.5 GB used; BackupTool pushes it to ~31 GB of 32 every night.
            (MetricNames.MemAvailableBytes, "", $"(CASE WHEN {backupRun} THEN 4.5 - 3.5 * least(1.0, since1 / 425.0) ELSE 4.5 + (m % 7) * 0.05 END) * {G}"),
            (MetricNames.MemCommittedBytes, "", $"36 * {G}"),
            (MetricNames.MemCommitLimitBytes, "", $"40 * {G}"),
            (MetricNames.DiskReadsPerSec, "_Total", "120 + m % 40"),
            (MetricNames.DiskWritesPerSec, "_Total", "60 + m % 20"),
            (MetricNames.DiskReadBytesPerSec, "_Total", "4e6 + (m % 13) * 1e5"),
            (MetricNames.DiskWriteBytesPerSec, "_Total", "2e6 + (m % 7) * 1e5"),
            (MetricNames.DiskReadLatencyMs, "_Total", "3 + (m % 5) * 0.2"),
            (MetricNames.DiskWriteLatencyMs, "_Total", "4.0"),
            // ~196 GB a month in + out.
            (MetricNames.NetBytesInPerSec, "Ethernet0", "27000.0"),
            (MetricNames.NetBytesOutPerSec, "Ethernet0", $"{196 * Gib / (30 * 86400) - 27000}"),
            (MetricNames.SqlPageLifeExpectancyS, Instance, $"CASE WHEN {pleDrop} THEN 120 + datediff('minute', {Ts(PleDrop)}, ts) * 113 ELSE 3500 + (m % 11) * 10 END"),
            (MetricNames.SqlTotalServerMemoryBytes, Instance, $"26 * {G}"),
            (MetricNames.SqlTargetServerMemoryBytes, Instance, $"26 * {G}"),
            (MetricNames.SqlBatchRequestsPerSec, Instance, "CASE WHEN biz THEN 220 ELSE 40 END"),
        };
        foreach (var (metric, instance, value) in metrics)
        {
            yield return $"""
                INSERT INTO metrics SELECT 'local', '{metric}', '{instance}', ts, v, v, v, 4, NULL
                FROM (SELECT ts, ({value})::DOUBLE AS v FROM {Minutes});
                """;
        }

        // Disks: 1.15 TB used in total: D: growing ~300 GB a year, C: steady at 90 GB.
        yield return string.Create(CultureInfo.InvariantCulture, $"""
            INSERT INTO disk_space
            SELECT 'local', {Ts(Start)} + to_hours(h), 'D:', 'Data', 'NTFS', (1.6 * 1024 * {G})::BIGINT,
                   ((1.6 * 1024 - (1.15 * 1024 - 90)) * {G} - h * (300 * {G} / 365 / 24) + {Days * 24} * (300 * {G} / 365 / 24))::BIGINT
            FROM range({Days * 24 + 1}) r(h)
            UNION ALL
            SELECT 'local', {Ts(Start)} + to_hours(h), 'C:', 'System', 'NTFS', (200 * {G})::BIGINT, (110 * {G})::BIGINT FROM range({Days * 24 + 1}) r(h);
            """);

        // IIS: URL rows per minute (site, method, url, count, average ms, maximum ms). Site 3 does not log bytes.
        var urls = new (int Site, string Url, string Count, string AvgMs, string MaxMs)[]
        {
            (1, "/reports/detail", $"CASE WHEN {burst} THEN 79 WHEN biz THEN 2 ELSE 0 END",
                $"CASE WHEN {burst} THEN 2000 + datediff('minute', {Ts(BurstStart)}, ts) * 12300 ELSE 800 END",
                $"CASE WHEN {burst} THEN 4000 + datediff('minute', {Ts(BurstStart)}, ts) * 16300 ELSE 1500 END"),
            (1, "/api/sync/v1", "4", "500 + m % 50", "900"),
            (1, "/api/sync/v2", "4", "100 + m % 10", "180"),
            (1, "/home", "CASE WHEN biz THEN 30 ELSE 3 END", "120", "600"),
            (1, "/api/orders", "CASE WHEN biz THEN 20 ELSE 1 END", "200", "900"),
            (2, "/portal", "CASE WHEN biz THEN 10 ELSE 2 END", "150", "700"),
            (3, "/intranet/default.aspx", "CASE WHEN biz THEN 5 ELSE 0 END", "90", "400"),
        };
        foreach (var (site, url, count, avg, max) in urls)
        {
            var bytes = site == 3 ? "NULL, NULL" : "c * 22000, c * 1500";
            yield return $"""
                INSERT INTO iis_requests
                SELECT 'local', {site}, 'GET', '{url}', ts, c, c, 0, 0, 0, a, a * 1.5, x, c * a, {bytes}
                FROM (SELECT ts, ({count})::INTEGER AS c, ({avg})::DOUBLE AS a, ({max})::DOUBLE AS x FROM {Minutes}) WHERE c > 0;
                """;
        }

        // The scanner: 80 requests a minute for 25 minutes on site 2, all 404, backup-file paths.
        string[] probes = ["/backup.zip", "/site.bak", "/db.sql.gz", "/www.tar.gz", "/old/backup.rar"];
        foreach (var probe in probes)
        {
            yield return $"""
                INSERT INTO iis_requests SELECT 'local', 2, 'GET', '{probe}', ts, 16, 0, 0, 16, 0, 5, 8, 12, 80, 16 * 1200, 16 * 300
                FROM {Minutes} WHERE {scan};
                """;
        }

        // Site totals (url NULL), from the URL rows.
        yield return """
            INSERT INTO iis_requests
            SELECT agent_id, site_id, '*', NULL, minute_utc, SUM(count), SUM(s2xx), SUM(s3xx), SUM(s4xx), SUM(s5xx),
                   SUM(time_sum_ms) / SUM(count), MAX(time_p95_ms), MAX(time_max_ms), SUM(time_sum_ms), SUM(bytes_sent), SUM(bytes_received)
            FROM iis_requests WHERE url IS NOT NULL GROUP BY agent_id, site_id, minute_utc;
            """;

        // Clients per minute: browsers in business hours, the sync client every minute, the storm client and the scanner.
        yield return $$"""
            INSERT INTO iis_clients
            SELECT 'local', 1, '198.51.100.' || (10 + k)::VARCHAR, ts, 10, 0, 0, 0, 1500, 600, 10 * 22000, 3,
                   '[{"url":"/home","count":6},{"url":"/api/orders","count":4}]', 'Mozilla/5.0'
            FROM {{Minutes}}, range(5) r(k) WHERE biz;
            """;
        yield return $$"""
            INSERT INTO iis_clients
            SELECT 'local', 1, '{{SyncClient}}', ts, 8, 0, 0, 0, 2400, 900, 8 * 22000, 2,
                   '[{"url":"/api/sync/v1","count":4},{"url":"/api/sync/v2","count":4}]', 'SyncAgent/2.1'
            FROM {{Minutes}};
            """;
        yield return $$"""
            INSERT INTO iis_clients
            SELECT 'local', 1, '{{StormClient}}', ts, 77, 0, 0, 0, 77 * (2000 + datediff('minute', {{Ts(BurstStart)}}, ts) * 12300),
                   4000 + datediff('minute', {{Ts(BurstStart)}}, ts) * 16300, 77 * 22000, 1,
                   '[{"url":"/reports/detail","count":77}]', 'ReportRunner/1.0'
            FROM {{Minutes}} WHERE {{burst}};
            """;
        yield return $$"""
            INSERT INTO iis_clients
            SELECT 'local', 2, '{{Scanner}}', ts, 80, 80, 80, 0, 400, 12, 80 * 1200, 5,
                   '[{"url":"/backup.zip","count":16},{"url":"/site.bak","count":16},{"url":"/db.sql.gz","count":16},{"url":"/www.tar.gz","count":16},{"url":"/old/backup.rar","count":16}]',
                   'Mozilla/5.0 (compatible; scanner)'
            FROM {{Minutes}} WHERE {{scan}};
            """;
    }

    // ------------------------------------------------------------------ snapshots (normal ingest)

    private static IEnumerable<BatchItem> Snapshots(int variant)
    {
        yield return Item(0, BatchKinds.HostSnapshot, new HostSnapshotPayload(End, Server, "Windows Server 2016 Standard", "10.0.14393", 14393, 7428, "1607",
            "Virtual CPU", 8, RamBytes, Start.AddDays(-30), 44 * 86400, "UTC", 0, "1.0.0"), ContractsJsonContext.Default.HostSnapshotPayload);
        yield return Item(0, BatchKinds.PerfProcesses, new ProcessesPayload(End.AddMinutes(-1), 60, [],
            [new(1200, "sqlservr", null, 4, 26L << 30, 26L << 30), new(2200, "w3wp", "TenantA", 2, 1L << 30, 1L << 30),
             new(3300, "BackupTool", null, 1, 2L << 30, 2L << 30)], new AgentFootprint(0.2, 60 << 20, 90 << 20)),
            ContractsJsonContext.Default.ProcessesPayload);

        yield return Iis();
        foreach (var item in Sql(variant))
        {
            yield return item;
        }

        foreach (var item in BackupToolLog())
        {
            yield return item;
        }
    }

    private static BatchItem Iis()
    {
        string[] full = ["date", "time", "s-ip", "cs-method", "cs-uri-stem", "cs-uri-query", "c-ip", "cs(User-Agent)", "sc-status", "sc-substatus",
            "sc-win32-status", "sc-bytes", "cs-bytes", "time-taken"];
        string[] noBytes = [.. full.Except(["sc-bytes", "cs-bytes"])];
        return Item(0, BatchKinds.IisSites, new IisSitesPayload(End, true,
        [
            new(1, Sites[0], @"D:\Logs\W3SVC1", "W3C", true, full, full, [], null, End, 0, 1_000_000, 0, null,
                [new("https", $"*:443:{Sites[0]}")], new IisRequestFiltering(true, [".config", ".bak"], [])),
            new(2, Sites[1], @"D:\Logs\W3SVC2", "W3C", true, full, full, [], null, End, 0, 300_000, 0, null,
                [new("https", $"*:443:{Sites[1]}")], new IisRequestFiltering(true, [".config"], [])),
            new(3, Sites[2], @"D:\Logs\W3SVC3", "W3C", true, noBytes, noBytes, ["sc-bytes", "cs-bytes"], null, End, 0, 50_000, 0, null,
                [new("http", "192.0.2.10:80:")], new IisRequestFiltering(true, [".config"], [])),
        ], null), ContractsJsonContext.Default.IisSitesPayload);
    }

    private static IEnumerable<BatchItem> Sql(int variant)
    {
        var sqlStart = Start.AddDays(-6);
        yield return Item(0, BatchKinds.SqlStatus, new SqlStatusPayload(End,
            [new(Instance, "tcp:127.0.0.1,1433", true, true, "Windows", @"NT SERVICE\SysLenseAgent", "13.0.5026.0", null, [], [])]),
            ContractsJsonContext.Default.SqlStatusPayload);
        yield return Item(0, BatchKinds.SqlMemory, new SqlMemoryPayload(Instance, End, 2_147_483_647, 0, 26L << 20, 26L << 20, 26L << 20, null, false,
            32L << 20, 1L << 20, "Available physical memory is low", [new("MEMORYCLERK_SQLBUFFERPOOL", 24L << 20)]), ContractsJsonContext.Default.SqlMemoryPayload);

        SqlDatabaseInfo Db(int id, string name, bool system, long rowsMb, long logMb) => new(id, name, "ONLINE", system ? "SIMPLE" : "FULL", 130, system, false,
            false, false, "CHECKSUM", system ? null : "READ_WRITE", Start.AddYears(-3),
            [new(name, "ROWS", $@"D:\Data\{name}.mdf", rowsMb, null, 256, null), new(name + "_log", "LOG", $@"D:\Data\{name}_log.ldf", logMb, null, 256, null)]);
        yield return Item(0, BatchKinds.SqlConfig, new SqlConfigPayload(Instance, End, Server, "13.0.5026.0", "SP2", null, "Standard Edition (64-bit)", 13,
            sqlStart, 8, 32L << 20, "Latin1_General_CI_AS", false, false,
            [new("max server memory (MB)", 2_147_483_647, 2_147_483_647), new("min server memory (MB)", 0, 0), new("max degree of parallelism", 4, 4),
             new("cost threshold for parallelism", 50, 50), new("optimize for ad hoc workloads", 1, 1), new("backup compression default", 1, 1)],
            [
                Db(1, "master", true, 6, 2), Db(2, "tempdb", true, 4096, 1024), Db(3, "model", true, 8, 8), Db(4, "msdb", true, 600, 50),
                Db(5, Databases[0], false, 5 * 1024, 1024), Db(6, Databases[1], false, 5 * 1024, 1024), Db(7, Databases[2], false, 6 * 1024, 2048),
            ], 4), ContractsJsonContext.Default.SqlConfigPayload);

        // Jobs: the history reaches back only 3 days.
        var historyFrom = End.AddDays(-3);
        SqlJob Job(string id, string name, string schedule, params SqlJobStep[] steps) =>
            new(id, name, true, "sa", "Database Maintenance", null, false, Start.AddYears(-2), Start.AddYears(-1), steps, [new(name, true, schedule, null)]);
        yield return Item(0, BatchKinds.SqlJobs, new SqlJobsPayload(Instance, End, historyFrom, 400,
        [
            Job("j-maint", "Nightly index maintenance", "Daily at 01:00",
                new SqlJobStep(1, "Indexes", "TSQL", "master", "EXECUTE dbo.IndexOptimize @Databases = 'USER_DATABASES'", "Quit with success", "Quit with failure")),
            Job("j-fullc", "Full backup TenantC", "Daily at 01:00",
                new SqlJobStep(1, "Backup", "TSQL", "master", "BACKUP DATABASE [TenantC] TO DISK = 'D:\\Backup\\TenantC.bak'", "Quit with success", "Quit with failure")),
            Job("j-recalc", "Nightly recalculation", "Daily at 03:00",
                new SqlJobStep(1, "Recalc", "TSQL", Databases[0], "EXEC dbo.RecalculateTotals", "Quit with success", "Quit with failure")),
        ]), ContractsJsonContext.Default.SqlJobsPayload);

        var runs = new List<SqlJobRun>();
        var historyId = 1000L;
        for (var night = End.Date.AddDays(-3); night < End; night = night.AddDays(1))
        {
            var maintMinutes = variant == 1 ? 70 : 45;
            runs.Add(new(historyId++, "j-maint", "Nightly index maintenance", 0, "(Job outcome)", night.AddHours(1), maintMinutes * 60, "Succeeded", 0, 0, "The job succeeded."));
            runs.Add(new(historyId++, "j-fullc", "Full backup TenantC", 0, "(Job outcome)", night.AddHours(1), 40 * 60, "Succeeded", 0, 0, "The job succeeded."));
            runs.Add(new(historyId++, "j-recalc", "Nightly recalculation", 1, "Recalc", night.AddHours(3), 95, "Failed", 50000, 16,
                "Transaction (Process ID 61) was deadlocked on lock resources with another process."));
            runs.Add(new(historyId++, "j-recalc", "Nightly recalculation", 0, "(Job outcome)", night.AddHours(3), 96, "Failed", 0, 0, "The job failed."));
        }

        yield return Item(0, BatchKinds.SqlJobHistory, new SqlJobHistoryPayload(Instance, runs), ContractsJsonContext.Default.SqlJobHistoryPayload);

        // Backups: full every night at 01:00 (TenantC with maintenance; A and B at 00:00), differentials every 2 h in the day, logs every 15 min.
        var backups = new List<SqlBackup>();
        var setId = 1L;
        for (var day = Start.Date; day < End; day = day.AddDays(1))
        {
            foreach (var db in Databases)
            {
                var c = db == Databases[2];
                var fullStart = day.AddHours(c ? 1 : 0);
                if (fullStart >= Start && fullStart < End)
                {
                    backups.Add(new(setId++, db, "Full", fullStart, fullStart.AddMinutes(c ? 40 : 20), (c ? 6L : 5L) << 30, (c ? 2L : 1L) << 30, false, false, "Disk", "FULL"));
                }

                for (var h = 8; h <= 20; h += 2)
                {
                    var at = day.AddHours(h);
                    if (at >= Start && at < End)
                    {
                        backups.Add(new(setId++, db, "Differential", at, at.AddMinutes(c ? 3 : 1), c ? 1L << 30 : 30L << 20, null, false, false, "Disk", "FULL"));
                    }
                }

                for (var q = 0; q < 96; q += 8)
                {
                    var at = day.AddMinutes(q * 15);
                    if (at >= Start && at < End)
                    {
                        backups.Add(new(setId++, db, "Log", at, at.AddMinutes(1), 20L << 20, null, false, false, "Disk", "FULL"));
                    }
                }
            }
        }

        foreach (var chunk in backups.Chunk(500))
        {
            yield return Item(0, BatchKinds.SqlBackups, new SqlBackupsPayload(Instance, chunk), ContractsJsonContext.Default.SqlBackupsPayload);
        }

        // Index maintenance (Ola Hallengren's CommandLog in master).
        var commands = new List<SqlMaintenanceCommand>();
        var id = 1L;
        for (var night = Start.Date.AddDays(1); night < End; night = night.AddDays(1))
        {
            var t = night.AddHours(1);
            foreach (var db in Databases)
            {
                if (variant == 1)
                {
                    // Rebuild everything, however little it is fragmented.
                    for (var i = 0; i < 20; i++)
                    {
                        var frag = i % 4 == 0 ? 35.0 : i % 2 == 0 ? 12.0 : 2.5;
                        commands.Add(new(id++, db, "dbo", Tables[i % Tables.Length], $"IX_{Tables[i % Tables.Length]}_{i}", "ALTER_INDEX", "REBUILD",
                            t, t.AddSeconds(65), 0, null, 40_000 + i * 1000, frag));
                        t = t.AddSeconds(70);
                    }
                }
                else
                {
                    // Reorganise multi-GB indexes that are only ~10% fragmented.
                    for (var i = 0; i < 2; i++)
                    {
                        commands.Add(new(id++, db, "dbo", "Documents", $"IX_Documents_{i}", "ALTER_INDEX", "REORGANIZE", t, t.AddMinutes(7), 0, null,
                            300_000 + i * 20_000, 9.5 + i));
                        t = t.AddMinutes(7.5);
                    }
                }
            }
        }

        foreach (var chunk in commands.Chunk(500))
        {
            yield return Item(0, BatchKinds.SqlCommandLog, new SqlCommandLogPayload(Instance, "master", chunk), ContractsJsonContext.Default.SqlCommandLogPayload);
        }

        // Indexes: the same schema in each database. A and B read the audit heap through a covering index with a
        // temporary-looking name; C has no such index and scans the heap ~2,000 times a day.
        var uptimeDays = (End - sqlStart).TotalDays;
        foreach (var db in Databases)
        {
            var c = db == Databases[2];
            var indexes = new List<SqlIndexInfo>
            {
                Index("Orders", 1, "PK_Orders", "CLUSTERED", "OrderId", null, 2_000_000, 900_000, 400_000, 0, 50_000),
                Index("Orders", 2, "IX_Orders_Customer", "NONCLUSTERED", "CustomerId", "OrderDate", 2_000_000, 120_000, 300_000, 0, 50_000),
                Index("Customers", 1, "PK_Customers", "CLUSTERED", "CustomerId", null, 200_000, 20_000, 200_000, 0, 5_000),
                Index("Documents", 1, "PK_Documents", "CLUSTERED", "DocumentId", null, 3_000_000, 4_000_000, 80_000, 0, 20_000),
                Index("AuditLog", 0, null, "HEAP", "", null, 5_000_000, 2_000_000, 0, c ? (long)(2_000 * uptimeDays) : 30, 400_000),
            };
            if (!c)
            {
                indexes.Add(Index("AuditLog", 2, "tmp_AuditLog_Entity", "NONCLUSTERED", "EntityId, CreatedUtc", "UserName, Action", 5_000_000, 400_000,
                    (long)(3_000 * uptimeDays), 0, 400_000));
            }

            yield return Item(0, BatchKinds.SqlIndexes, new SqlIndexesPayload(Instance, db, End, sqlStart, indexes, []), ContractsJsonContext.Default.SqlIndexesPayload);
            yield return Item(0, BatchKinds.SqlFragmentation, new SqlFragmentationPayload(Instance, db, End,
                [new("dbo", "AuditLog", 0, null, 1, "DETAILED", 0, 250_000, 5_000_000, 12), new("dbo", "Documents", 1, "PK_Documents", 1, "LIMITED", 8, 400_000, null, null)]),
                ContractsJsonContext.Default.SqlFragmentationPayload);
        }

        // Query statistics: hourly plan cache deltas; nothing slow on average.
        var queries = new List<BatchItem>();
        for (var h = Start; h < End; h = h.AddHours(1))
        {
            var business = h.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && h.Hour is >= 8 and < 18;
            var n = business ? 600 : 60;
            queries.Add(Item(0, BatchKinds.SqlQueries, new SqlQueriesPayload(Instance, h, h.AddHours(1), SqlQuerySources.PlanCache,
            [
                new(Databases[0], "0x01", "0xA1", "SELECT d.DocumentId, d.Title FROM dbo.Documents d JOIN dbo.Orders o ON o.OrderId = d.OrderId WHERE o.CustomerId = @p1",
                    null, n, n * 40.0, n * 120.0, 900, n * 2_000L, 0, 0, null),
                new(Databases[2], "0x02", "0xA2", "SELECT TOP (50) * FROM dbo.AuditLog WHERE EntityId = @p1 ORDER BY CreatedUtc DESC", null, n / 2, n * 150.0,
                    n * 400.0, 2_500, n * 60_000L, n * 100L, 0, null),
                new(Databases[1], "0x03", "0xA3", "UPDATE dbo.Orders SET Status = @p1 WHERE OrderId = @p2", null, n, n * 2.0, n * 5.0, 40, n * 10L, 0, n, null),
            ]), ContractsJsonContext.Default.SqlQueriesPayload));
        }

        foreach (var q in queries)
        {
            yield return q;
        }

        // Running statements during the burst: the report query, slower each minute.
        var samples = Enumerable.Range(0, BurstMinutes).Select(i => new SqlRequestSample(BurstStart.AddMinutes(i).AddSeconds(30), 70 + i % 5, Databases[0],
            "running", "SELECT", "CXPACKET", 200, null, false, 20_000 + i * 9_000, 2_000 + i * 14_000, 5_000_000, 0, 4, 200_000, "0x09",
            "SELECT r.* FROM dbo.ReportLines r JOIN dbo.Documents d ON d.DocumentId = r.DocumentId WHERE r.ReportId = @p1", "t09", null, "WEB", "ReportService", "app",
            0)).ToList();
        samples.Add(new(PleDrop.AddSeconds(15), 90, Databases[2], "suspended", "BACKUP DATABASE", "BACKUPIO", 800, null, false, 5_000, 1_200_000, 0, 0, 1, null,
            null, "BACKUP DATABASE [TenantC] TO DISK = 'D:\\Backup\\TenantC.bak'", "t10", null, Server, "SQLAgent - TSQL JobStep", "sa", 0));
        yield return Item(0, BatchKinds.SqlRequests, new SqlRequestsPayload(Instance, samples), ContractsJsonContext.Default.SqlRequestsPayload);
    }

    private static readonly string[] Tables = ["Orders", "Customers", "Documents", "AuditLog", "Invoices"];

    private static SqlIndexInfo Index(string table, int id, string? name, string type, string keys, string? included, long rows, long sizeKb, long seeks,
        long scans, long updates) =>
        new("dbo", table, id, name, type, id == 1, id == 1, false, null, keys, included, rows, sizeKb, seeks, scans, 0, updates, End.AddMinutes(-1), End.AddMinutes(-1));

    /// <summary>BackupTool: compresses and uploads every night from 01:00 to 09:30, into business hours.</summary>
    private static IEnumerable<BatchItem> BackupToolLog()
    {
        yield return Item(0, BatchKinds.AppLogSources, new AppLogSourcesPayload(End,
            [new(BackupTool, @"D:\BackupTool\Logs", "*.log", "regex", "Generic", 14, 1, End, 0, 5_000, 0, null)]), ContractsJsonContext.Default.AppLogSourcesPayload);
        var entries = new List<AppLogEntry>();
        for (var night = Start.Date.AddDays(1); night < End; night = night.AddDays(1))
        {
            var start = night.AddHours(1);
            var end = night.AddHours(9).AddMinutes(30);
            entries.Add(new(BackupTool, start, "Information", "Compress and upload started", "nightly_upload:start", null, null, null, null, null, "upload.log", 1));
            if (end <= End)
            {
                entries.Add(new(BackupTool, end, "Information", "Compress and upload finished", "nightly_upload:end", null, (end - start).TotalMilliseconds,
                    40L << 30, null, null, "upload.log", 1));
            }
        }

        yield return Item(0, BatchKinds.AppLogEntries, new AppLogEntriesPayload(entries), ContractsJsonContext.Default.AppLogEntriesPayload);
    }
}
