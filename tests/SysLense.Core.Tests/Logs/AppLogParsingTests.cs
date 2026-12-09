using SysLense.Contracts.Payloads;
using SysLense.Core.Logs;
using SysLense.Core.Text;

namespace SysLense.Core.Tests.Logs;

internal static class LogFixtures
{
    public static string Path(params string[] parts) => System.IO.Path.Combine([AppContext.BaseDirectory, "fixtures", "customlogs", .. parts]);

    public static AppLogSourceOptions Source(string? preset = null, string? pattern = null, string? timeZone = "UTC") =>
        new() { Name = "test", Folder = "C:\\logs", Preset = preset, Pattern = pattern, TimeZone = timeZone };

    public static List<AppLogEntry> ParseFile(AppLogSourceOptions source, string file, out int rejected)
    {
        var (entries, r) = AppLogFormat.Create(source).ParseLines(File.ReadAllLines(file), System.IO.Path.GetFileName(file), TextRedactor.Default, 200, 4000);
        rejected = r;
        return entries;
    }
}

public sealed class AppLogValuesTests
{
    [Theory]
    [InlineData("INFO", AppLogLevels.Information)]
    [InlineData("inf", AppLogLevels.Information)]
    [InlineData("Warning", AppLogLevels.Warning)]
    [InlineData("WRN", AppLogLevels.Warning)]
    [InlineData("ERR", AppLogLevels.Error)]
    [InlineData("FATAL", AppLogLevels.Critical)]
    [InlineData("Fatal", AppLogLevels.Critical)]
    [InlineData("FTL", AppLogLevels.Critical)]
    [InlineData("VRB", AppLogLevels.Trace)]
    [InlineData("DEBUG", AppLogLevels.Debug)]
    [InlineData("chatty", null)]
    [InlineData("", null)]
    public void Levels_AreNormalised(string text, string? level) => AppLogValues.Level(text).Should().Be(level);

    [Theory]
    [InlineData("1500", 1, 1500)]
    [InlineData("3", 1000, 3000)]
    [InlineData("250ms", 1, 250)]
    [InlineData("1.5s", 1, 1500)]
    [InlineData("2m 3s", 1, 123_000)]
    [InlineData("1h 13m 29s", 1, 4_409_000)]
    [InlineData("44m 27s", 1, 2_667_000)]
    [InlineData("3.2 seconds", 1, 3200)]
    [InlineData("12 minutes", 1, 720_000)]
    [InlineData("00:21:42", 1, 1_302_000)]
    [InlineData("01:13:29", 1, 4_409_000)]
    [InlineData("00:00:01.250", 1, 1250)]
    [InlineData("21:42", 1, 1_302_000)]
    [InlineData("1.02:00:00", 1, 93_600_000)]
    public void Durations_ParseToMilliseconds(string text, double bareUnitMs, double expected) =>
        AppLogValues.DurationMs(text, bareUnitMs).Should().BeApproximately(expected, 0.001);

    [Theory]
    [InlineData("soon")]
    [InlineData("5 parsecs")]
    [InlineData("")]
    public void UnknownDurations_AreNull(string text) => AppLogValues.DurationMs(text).Should().BeNull();

    [Theory]
    [InlineData("12345", 12345L)]
    [InlineData("12,345 bytes", 12345L)]
    [InlineData("350MB", 350L * 1024 * 1024)]
    [InlineData("1 KB", 1024L)]
    [InlineData("41.5 GB", 44_560_285_696L)]
    [InlineData("41,5 GB", 44_560_285_696L)]
    [InlineData("1.5 GiB", 1_610_612_736L)]
    public void Sizes_ParseToBytes(string text, long expected) => AppLogValues.SizeBytes(text).Should().Be(expected);

    [Theory]
    [InlineData("2.28 MB/s", 2.28 * 1024 * 1024)]
    [InlineData("800 KB/sec", 800 * 1024.0)]
    [InlineData("800 kB/s", 800 * 1024.0)]
    [InlineData("100 Mbps", 12_500_000.0)]
    [InlineData("100 Mbit/s", 12_500_000.0)]
    [InlineData("5 MBps", 5 * 1024 * 1024.0)]
    public void Speeds_ParseToBytesPerSecond(string text, double expected) =>
        AppLogValues.BytesPerSecond(text).Should().BeApproximately(expected, 0.5);

    [Fact]
    public void Timestamps_HonourOffsets_ElseTheConfiguredZone()
    {
        var utc = TimeZoneInfo.Utc;
        Parse("2025-11-25 04:00:01", utc).Should().Be(new DateTime(2025, 11, 25, 4, 0, 1, DateTimeKind.Utc));
        Parse("2025-11-25 04:00:01,123", utc).Should().Be(new DateTime(2025, 11, 25, 4, 0, 1, 123, DateTimeKind.Utc));
        Parse("2025-11-25T04:00:01.1234567Z", utc).Should().Be(new DateTime(2025, 11, 25, 4, 0, 1, DateTimeKind.Utc).AddTicks(1_234_567));
        Parse("2025-11-25T05:00:01+01:00", utc).Should().Be(new DateTime(2025, 11, 25, 4, 0, 1, DateTimeKind.Utc));

        var cet = AppLogValues.Zone("W. Europe Standard Time")!;
        Parse("2025-11-25 05:00:00", cet).Should().Be(new DateTime(2025, 11, 25, 4, 0, 0, DateTimeKind.Utc), "CET is UTC+1 in November");
        Parse("2025-07-25 06:00:00", cet).Should().Be(new DateTime(2025, 7, 25, 4, 0, 0, DateTimeKind.Utc), "CEST is UTC+2 in July");
        Parse("2025-03-30 02:30:00", cet).Should().Be(new DateTime(2025, 3, 30, 1, 30, 0, DateTimeKind.Utc), "a time skipped by DST uses the standard offset");

        AppLogValues.TryTimestamp("25/11/2025 04:00", [], utc, out _).Should().BeFalse("non-ISO dates need an explicit format");
        AppLogValues.TryTimestamp("25/11/2025 04:00", ["dd/MM/yyyy HH:mm"], utc, out var exact).Should().BeTrue();
        exact.Should().Be(new DateTime(2025, 11, 25, 4, 0, 0, DateTimeKind.Utc));
        AppLogValues.TryTimestamp("not a date", [], utc, out _).Should().BeFalse();

        static DateTime Parse(string text, TimeZoneInfo zone)
        {
            AppLogValues.TryTimestamp(text, [], zone, out var value).Should().BeTrue(text);
            value.Kind.Should().Be(DateTimeKind.Utc);
            return value;
        }
    }

    [Fact]
    public void Zones_AcceptLocalUtcWindowsAndIanaIds()
    {
        AppLogValues.Zone(null).Should().Be(TimeZoneInfo.Local);
        AppLogValues.Zone("local").Should().Be(TimeZoneInfo.Local);
        AppLogValues.Zone("UTC").Should().Be(TimeZoneInfo.Utc);
        AppLogValues.Zone("GMT Standard Time").Should().NotBeNull();
        AppLogValues.Zone("Europe/London").Should().NotBeNull();
        AppLogValues.Zone("Mars/Olympus_Mons").Should().BeNull();
    }
}

public sealed class AppLogFormatTests
{
    [Fact]
    public void Presets_AreGenericLayoutsOnly()
    {
        AppLogFormat.Presets.Keys.Should().BeEquivalentTo("Generic", "Serilog", "NLog", "Log4Net", "Clef", "JsonLines");
        AppLogFormat.Presets.Values.Should().OnlyContain(p => p.Events.Count == 0, "event and job rules are user configuration, not product presets");
    }

    [Fact]
    public void GenericPreset_ReadsLevels_MultiLineTraces_AndRedacts()
    {
        var entries = LogFixtures.ParseFile(LogFixtures.Source("Generic"), LogFixtures.Path("generic", "app-20251125.log"), out var rejected);

        rejected.Should().Be(1, "the stack frame before the first entry belongs to an earlier file");
        entries.Select(e => e.Level).Should().Equal(AppLogLevels.Information, AppLogLevels.Warning, AppLogLevels.Error, AppLogLevels.Debug,
            AppLogLevels.Critical, AppLogLevels.Information);
        entries[1].Message.Should().Be("Slow query detected (5234 ms) for ***");
        entries[1].TimestampUtc.Should().Be(new DateTime(2025, 11, 25, 10, 29, 3, 512, DateTimeKind.Utc));

        var error = entries[2];
        error.Lines.Should().Be(5, "first line, exception, two frames and the blank line");
        error.Message.Should().StartWith("Unhandled exception processing request\nSystem.InvalidOperationException: Sequence contains no elements\n")
            .And.Contain("ReportController.GetReportDetail");
        error.TimestampUtc.Should().Be(new DateTime(2025, 11, 25, 10, 30, 12, 4, DateTimeKind.Utc));
        error.File.Should().Be("app-20251125.log");
    }

    [Fact]
    public void SerilogPreset_ReadsTheDefaultFileLayout_WithOffsets()
    {
        var entries = LogFixtures.ParseFile(LogFixtures.Source("Serilog"), LogFixtures.Path("serilog", "worker-20251125.txt"), out var rejected);

        rejected.Should().Be(0);
        entries.Select(e => e.Level).Should().Equal(AppLogLevels.Information, AppLogLevels.Warning, AppLogLevels.Error, AppLogLevels.Debug,
            AppLogLevels.Critical);
        entries[0].TimestampUtc.Should().Be(new DateTime(2025, 11, 25, 9, 15, 1, 123, DateTimeKind.Utc), "the +01:00 offset wins over the zone");
        entries[0].Message.Should().Be("Starting SampleApp.Worker 1.0.0");
        entries[2].Lines.Should().Be(3);
        entries[2].Message.Should().Contain("System.TimeoutException");
    }

    [Fact]
    public void NLogPreset_ReadsTheDefaultLayout_AndKeepsTheLogger()
    {
        var entries = LogFixtures.ParseFile(LogFixtures.Source("NLog"), LogFixtures.Path("nlog", "sync-2025-11-25.log"), out var rejected);

        rejected.Should().Be(0);
        entries.Select(e => e.Level).Should().Equal(AppLogLevels.Information, AppLogLevels.Warning, AppLogLevels.Error, AppLogLevels.Debug);
        entries[0].TimestampUtc.Should().Be(new DateTime(2025, 11, 25, 10, 15, 1, DateTimeKind.Utc).AddTicks(1_234_000));
        entries[1].Attributes.Should().Contain("logger", "SampleApp.Sync.Client");
        entries[1].Message.Should().Be("Sync of TenantA took 3.2 seconds");
        entries[2].Lines.Should().Be(2);
    }

    [Fact]
    public void Log4NetPreset_ReadsThreadLevelLoggerAndContext()
    {
        var entries = LogFixtures.ParseFile(LogFixtures.Source("Log4Net"), LogFixtures.Path("log4net", "import.log"), out var rejected);

        rejected.Should().Be(0);
        entries.Select(e => e.Level).Should().Equal(AppLogLevels.Information, AppLogLevels.Warning, AppLogLevels.Error, AppLogLevels.Debug);
        entries[0].Message.Should().Be("Service starting");
        entries[1].Attributes.Should().Contain("thread", "Worker-3").And.Contain("logger", "SampleApp.Import.FileWatcher");
        entries[1].Message.Should().Be("File orders.csv is locked, retrying");
        entries[1].TimestampUtc.Should().Be(new DateTime(2025, 11, 25, 10, 15, 2, 456, DateTimeKind.Utc));
        entries[2].Lines.Should().Be(3);
        entries[3].Message.Should().Be("Heartbeat", "the context part is optional");
    }

    [Theory]
    [InlineData("generic/app-20251125.log", "Generic")]
    [InlineData("serilog/worker-20251125.txt", "Serilog")]
    [InlineData("nlog/sync-2025-11-25.log", "NLog")]
    [InlineData("log4net/import.log", "Log4Net")]
    public void Detect_RanksTheMatchingPresetFirst(string file, string expected)
    {
        var lines = File.ReadAllLines(LogFixtures.Path(file.Split('/')));

        var ranked = AppLogFormat.Detect(lines, "UTC");

        ranked[0].Preset.Should().Be(expected);
        ranked[0].Share.Should().BeGreaterThan(0.8);
    }

    [Fact]
    public void Detect_RecognisesJson_AndNothingForUnknownText()
    {
        AppLogFormat.Detect(File.ReadAllLines(LogFixtures.Path("clef", "app-20251125.clef")))[0].Preset.Should().BeOneOf("Clef", "JsonLines");
        AppLogFormat.Detect(["hello", "world"]).Should().BeEmpty();
        AppLogFormat.Detect(["", "  "]).Should().BeEmpty();
    }

    [Fact]
    public void ClefPreset_RendersTemplates_AndKeepsExceptions()
    {
        var entries = LogFixtures.ParseFile(LogFixtures.Source("Clef"), LogFixtures.Path("clef", "app-20251125.clef"), out var rejected);

        rejected.Should().Be(1);
        entries.Should().HaveCount(4);
        entries[0].Level.Should().Be(AppLogLevels.Information, "CLEF omits @l for Information");
        entries[0].Message.Should().Be("Uploaded report.pdf in 1532 ms");
        entries[0].DurationMs.Should().Be(1532, "ElapsedMilliseconds is a default duration field");
        entries[0].Attributes.Should().Contain("File", "report.pdf").And.Contain("SourceContext", "SampleApp.Upload");
        entries[1].TimestampUtc.Should().Be(new DateTime(2025, 11, 25, 9, 29, 5, DateTimeKind.Utc));
        entries[1].Attributes.Should().Contain("Attempt", "2");
        entries[2].Message.Should().Be("Failed to send mail to ***\nSystem.Net.Mail.SmtpException: Failure sending mail.\r\n   at SampleApp.Mail.Sender.Send()");
        entries[2].Attributes.Should().Contain("Recipient", "***");
        entries[3].Level.Should().Be(AppLogLevels.Critical);
    }

    [Fact]
    public void JsonLines_UseConfiguredFieldNames()
    {
        var source = new AppLogSourceOptions { Name = "custom", Folder = "C:\\l", Format = "jsonl", TimeZone = "UTC", DurationUnit = "s" };
        source.Fields["timestamp"] = "when";
        source.Fields["message"] = "text";
        source.Fields["duration"] = "took";
        source.Fields["entity"] = "db";
        var format = AppLogFormat.Create(source);

        format.TryParseStart("""{"when":"2025-11-25 04:00:00","text":"done","took":2.5,"db":"Shop","level":"warn"}""", out var start).Should().BeTrue();
        var entry = format.Finish(start, [], "x.json", TextRedactor.Default, 1000);
        entry.Message.Should().Be("done");
        entry.DurationMs.Should().Be(2500);
        entry.Entity.Should().Be("Shop");
        entry.Level.Should().Be(AppLogLevels.Warning);
        format.TryParseStart("""{"text":"no timestamp"}""", out _).Should().BeFalse();
        format.TryParseStart("""[1,2,3]""", out _).Should().BeFalse();
    }

    [Fact]
    public void EventRules_TagEntries_AndJobRulesComeFirst()
    {
        var source = LogFixtures.Source("Generic");
        source.Events.Add(new AppLogEventRuleOptions { Name = "heartbeat", Pattern = @"\bheartbeat\b(?=.*?(?<jobs>\d+)\s+jobs)" });
        source.Events.Add(new AppLogEventRuleOptions { Name = "anything_started", Pattern = "started" });
        source.Jobs.Add(new AppLogJobOptions { Name = "export", Start = @"^Export started for (?<job>\w+)" });
        var format = AppLogFormat.Create(source);
        format.Events.Select(e => e.Name).Should().Equal("export:start", "heartbeat", "anything_started");

        format.TryParseStart("[2025-11-25 03:59:58] [INFO] Worker heartbeat, 3 jobs scheduled today", out var start).Should().BeTrue();
        var entry = format.Finish(start, [], "f", TextRedactor.Default, 1000);
        entry.Event.Should().Be("heartbeat");
        entry.Attributes.Should().Contain("jobs", "3");

        format.TryParseStart("[2025-11-25 04:00:00] [INFO] Export started for TenantA", out start).Should().BeTrue();
        entry = format.Finish(start, [], "f", TextRedactor.Default, 1000);
        entry.Event.Should().Be("export:start");
        entry.Entity.Should().Be("TenantA", "the job instance is what the entry is about");
    }

    [Theory]
    [InlineData("Nope", null, null, null, "unknown preset 'Nope'")]
    [InlineData(null, null, null, null, "needs a Pattern")]
    [InlineData(null, @"^(?<ts>\S+) (?<message>.*)$", null, null, "named group 'timestamp'")]
    [InlineData(null, @"^(?<timestamp>[", null, null, "not a valid regular expression")]
    [InlineData("Generic", null, "Mars/Olympus_Mons", null, "unknown TimeZone")]
    [InlineData("Generic", null, null, "LOUD", "unknown MinLevel")]
    public void InvalidSources_AreRejectedWithAReason(string? preset, string? pattern, string? zone, string? minLevel, string expected)
    {
        var source = new AppLogSourceOptions { Name = "x", Folder = "C:\\l", Preset = preset, Pattern = pattern, TimeZone = zone, MinLevel = minLevel };
        AppLogFormat.Validate(source).Should().Contain(expected);
    }

    [Fact]
    public void InvalidJobsAndEvents_AreRejectedWithAReason()
    {
        static string? Check(Action<AppLogSourceOptions> configure)
        {
            var s = LogFixtures.Source("Generic");
            configure(s);
            return AppLogFormat.Validate(s);
        }

        Check(s => s.Jobs.Add(new AppLogJobOptions { Name = "bad name", Start = "x" })).Should().Contain("not a valid job name");
        Check(s => s.Jobs.Add(new AppLogJobOptions { Name = "a:b", Start = "x" })).Should().Contain("not a valid job name");
        Check(s => s.Jobs.Add(new AppLogJobOptions { Name = "export" })).Should().Contain("needs at least one of Start, End or Failed");
        Check(s =>
        {
            s.Jobs.Add(new AppLogJobOptions { Name = "export", Start = "x" });
            s.Jobs.Add(new AppLogJobOptions { Name = "Export", End = "y" });
        }).Should().Contain("defined twice");
        Check(s => s.Jobs.Add(new AppLogJobOptions { Name = "export", End = "(" })).Should().Contain("Jobs 'export' end");
        Check(s => s.Events.Add(new AppLogEventRuleOptions { Name = "x:start", Pattern = "x" })).Should().Contain("reserved for job events");
        Check(s => s.Jobs.Add(new AppLogJobOptions { Name = "export", Start = "x", Failed = "y" })).Should().BeNull();
    }

    [Fact]
    public void MinLevel_DecidesWhichEntriesAreSent()
    {
        var source = LogFixtures.Source("Generic");
        source.MinLevel = "Error";
        var format = AppLogFormat.Create(source);
        var entries = LogFixtures.ParseFile(source, LogFixtures.Path("generic", "app-20251125.log"), out _);
        entries.Where(format.IsNotable).Select(e => e.Level).Should().Equal(AppLogLevels.Error, AppLogLevels.Critical);
    }
}

public sealed class AppLogJobsTests
{
    private static readonly string[] s_sample =
    [
        "[2025-11-25 01:00:00] [INFO] Export started for TenantA",
        "[2025-11-25 01:00:05] [INFO] Export started for TenantB",
        "[2025-11-25 01:10:00] [INFO] Export finished for TenantA, 120 MB",
        "[2025-11-25 01:20:00] [INFO] Export failed for TenantB: disk full",
        "[2025-11-25 02:00:00] [INFO] Export started for TenantA",
        "[2025-11-25 02:30:00] [INFO] Export started for TenantA",
        "[2025-11-25 03:00:00] [INFO] Export finished for TenantC in 5m, 10 MB",
    ];

    internal static AppLogSourceOptions ExportSource()
    {
        var source = LogFixtures.Source("Generic");
        source.Jobs.Add(new AppLogJobOptions
        {
            Name = "export",
            Start = @"^Export started for (?<job>\w+)",
            End = @"^Export finished for (?<job>\w+)(?: in (?<duration>\S+))?, (?<size>\d+ [KMG]B)",
            Failed = @"^Export failed for (?<job>\w+)",
        });
        return source;
    }

    private static DateTime T(int h, int m, int s = 0) => new(2025, 11, 25, h, m, s, DateTimeKind.Utc);

    [Fact]
    public void Runs_PairStartsWithEndsPerInstance_NewestFirst()
    {
        var (entries, _) = AppLogFormat.Create(ExportSource()).ParseLines(s_sample, "f", TextRedactor.Default, 10, 1000);
        entries[3].Level.Should().Be(AppLogLevels.Error, "a failure raises the line to Error");

        var runs = AppLogJobs.Runs(entries);

        runs.Select(r => (r.Instance, r.Outcome, r.StartUtc)).Should().Equal(
            ("TenantC", AppLogJobs.Succeeded, T(2, 55)),
            ("TenantA", AppLogJobs.Running, T(2, 30)),
            ("TenantA", AppLogJobs.NoEnd, T(2, 0)),
            ("TenantB", AppLogJobs.FailedOutcome, T(1, 0, 5)),
            ("TenantA", AppLogJobs.Succeeded, T(1, 0)));
        runs.Should().OnlyContain(r => r.Job == "export" && r.Source == "test");
        runs[0].DurationMs.Should().Be(300_000, "an end without a start uses the logged duration");
        runs[0].EndUtc.Should().Be(T(3, 0));
        runs[3].DurationMs.Should().Be(1_195_000, "without a logged duration it is end − start");
        runs[3].Message.Should().Contain("disk full");
        runs[4].SizeBytes.Should().Be(120L * 1024 * 1024);
        runs[1].EndUtc.Should().BeNull();
    }

    [Fact]
    public void Runs_IgnoreOtherEvents_AndKeepSourcesApart()
    {
        AppLogEntry E(string source, DateTime ts, string? ev, string? job = null) =>
            new(source, ts, AppLogLevels.Information, "m", ev, null, null, null, null, job is null ? null : new Dictionary<string, string> { ["job"] = job }, "f", 1);

        var runs = AppLogJobs.Runs(
        [
            E("A", T(1, 0), "sync:start"),
            E("B", T(1, 1), "sync:end"),
            E("A", T(1, 2), "heartbeat"),
            E("A", T(1, 3), null),
            E("A", T(1, 4), "sync:end"),
        ]);

        runs.Select(r => (r.Source, r.StartUtc, r.EndUtc)).Should().Equal(("B", (DateTime?)null, T(1, 1)), ("A", T(1, 0), T(1, 4)));
        runs[1].DurationMs.Should().Be(240_000);
        runs[1].Instance.Should().BeNull("no job group: one run at a time per job");
    }

    [Theory]
    [InlineData("export:start", true, "export", "start")]
    [InlineData("a.b-c_d:failed", true, "a.b-c_d", "failed")]
    [InlineData("export:paused", false, "", "")]
    [InlineData("export", false, "", "")]
    [InlineData(null, false, "", "")]
    public void EventNames_RoundTrip(string? name, bool ok, string job, string phase)
    {
        AppLogJobs.TryParseEvent(name, out var j, out var p).Should().Be(ok);
        if (ok)
        {
            (j, p).Should().Be((job, phase));
            AppLogJobs.EventName(j, p).Should().Be(name);
        }
    }
}

public sealed class LogSourceWizardTests
{
    [Fact]
    public void Test_ParsesTheSample_AndFindsJobRuns()
    {
        var sample = string.Join("\r\n", File.ReadAllLines(LogFixtures.Path("generic", "app-20251125.log")))
            + "\n[2025-11-25 11:00:00] [INFO] Export started for TenantA\n[2025-11-25 11:05:00] [INFO] Export finished for TenantA, 1 MB";
        var source = AppLogJobsTests.ExportSource();

        var result = LogSourceWizard.Test(source, sample);

        result.Error.Should().BeNull();
        result.Entries.Should().HaveCount(8);
        result.Rejected.Should().Be(1);
        result.Notable.Should().Be(5, "the warning, error, critical and the two job events");
        result.Runs.Should().ContainSingle().Which.DurationMs.Should().Be(300_000);
        result.Entries[1].Message.Should().EndWith("for ***", "the sample is redacted like real data");
    }

    [Fact]
    public void Test_ReportsAnInvalidDefinition()
    {
        var result = LogSourceWizard.Test(LogFixtures.Source(pattern: "^(?<timestamp>["), "x");

        result.Error.Should().Contain("not a valid regular expression");
        result.Entries.Should().BeEmpty();
        result.Lines.Should().Be(1);
    }

    [Fact]
    public void SampleLines_AreLimited()
    {
        LogSourceWizard.SampleLines(null).Should().BeEmpty();
        LogSourceWizard.SampleLines("a\r\nb\nc").Should().Equal("a", "b", "c");
        LogSourceWizard.SampleLines(string.Join('\n', Enumerable.Repeat("x", LogSourceWizard.MaxSampleLines + 10))).Should().HaveCount(LogSourceWizard.MaxSampleLines);
        LogSourceWizard.SampleLines(new string('y', LogSourceWizard.MaxSampleChars + 10)).Single().Length.Should().Be(LogSourceWizard.MaxSampleChars);
    }

    [Fact]
    public void ToJson_WritesOnlyWhatIsSet()
    {
        var source = AppLogJobsTests.ExportSource();
        source.Name = "Exporter";
        source.Folder = @"D:\Apps\Exporter\logs";

        var json = LogSourceWizard.ToJson(source);

        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var root = doc.RootElement;
        root.GetProperty("Name").GetString().Should().Be("Exporter");
        root.GetProperty("Folder").GetString().Should().Be(@"D:\Apps\Exporter\logs");
        root.GetProperty("Preset").GetString().Should().Be("Generic");
        root.GetProperty("TimeZone").GetString().Should().Be("UTC");
        var job = root.GetProperty("Jobs").EnumerateArray().Single();
        job.GetProperty("Name").GetString().Should().Be("export");
        job.GetProperty("Failed").GetString().Should().Be(@"^Export failed for (?<job>\w+)");
        root.TryGetProperty("Pattern", out _).Should().BeFalse();
        root.TryGetProperty("Events", out _).Should().BeFalse();
        root.TryGetProperty("Fields", out _).Should().BeFalse();
        root.TryGetProperty("Recursive", out _).Should().BeFalse();
    }
}
