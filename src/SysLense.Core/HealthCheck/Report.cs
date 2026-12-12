namespace SysLense.Core.HealthCheck;

/// <summary>How important a finding is. Ordered: the most important first.</summary>
public enum Severity
{
    /// <summary>Fix soon: it hurts now, or will.</summary>
    High,
    /// <summary>Worth fixing.</summary>
    Medium,
    /// <summary>Good to know; cheap to fix.</summary>
    Low,
}

/// <summary>The overall state of the server in a report.</summary>
public enum OverallState
{
    /// <summary>No high or medium findings.</summary>
    Healthy,
    /// <summary>Medium findings only.</summary>
    WorthALook,
    /// <summary>At least one high finding.</summary>
    NeedsAttention,
}

/// <summary>
/// One result of a rule (SPEC §6.2): what was found, the numbers and times behind it, why it matters, what to do and
/// a script where useful. Scripts are suggestions: SysLense never runs them.
/// </summary>
/// <param name="Rule">The rule's id, e.g. <c>sql-max-memory</c>.</param>
/// <param name="Key">Rule and subject, stable from one report to the next ("Expected — ignore" notes use it).</param>
/// <param name="Severity">How important it is.</param>
/// <param name="Title">One line.</param>
/// <param name="Evidence">Numbers and times, one line each.</param>
/// <param name="Why">Why it matters.</param>
/// <param name="Action">The first thing to do, one line (the summary's top 3 come from here).</param>
/// <param name="Steps">What to do, in more detail.</param>
/// <param name="Script">A script to review and run, or null.</param>
/// <param name="ScriptLanguage">"sql", "powershell" or "cmd".</param>
public sealed record Finding(
    string Rule,
    string Key,
    Severity Severity,
    string Title,
    IReadOnlyList<string> Evidence,
    string Why,
    string Action,
    IReadOnlyList<string> Steps,
    string? Script = null,
    string? ScriptLanguage = null);

/// <summary>A finding hidden by a server note ("Expected — ignore", SPEC §6.5).</summary>
public sealed record IgnoredFinding(Finding Finding, string Note);

/// <summary>A server note: a finding key marked as expected, with the user's reason.</summary>
public sealed record ServerNote(string Key, string Title, string Note, DateTime UpdatedUtc);

/// <summary>A name that the Anonymise option and "Copy for AI" replace with a generic label.</summary>
/// <param name="Kind">One of <see cref="NameKinds"/>.</param>
/// <param name="Name">The real name as it appears in the report.</param>
public sealed record NamedEntity(string Kind, string Name);

/// <summary>Kinds of <see cref="NamedEntity"/>, each with its own generic label.</summary>
public static class NameKinds
{
    /// <summary>Names of kind "server".</summary>
    public const string Server = "server";
    /// <summary>Names of kind "instance".</summary>
    public const string Instance = "instance";
    /// <summary>Names of kind "site".</summary>
    public const string Site = "site";
    /// <summary>Names of kind "host".</summary>
    public const string Host = "host";
    /// <summary>Names of kind "database".</summary>
    public const string Database = "database";
    /// <summary>Names of kind "table".</summary>
    public const string Table = "table";
    /// <summary>Names of kind "index".</summary>
    public const string Index = "index";
    /// <summary>Names of kind "user".</summary>
    public const string User = "user";
    /// <summary>Names of kind "ip".</summary>
    public const string Ip = "ip";
}

/// <summary>
/// A health check report (SPEC §6.3): summary, resource usage, worst moments, findings, server size and coverage.
/// Times are UTC; they are shown in the server's time zone (<see cref="TimeZoneId"/>).
/// </summary>
public sealed record HealthReport(
    string Id,
    DateTime CreatedUtc,
    DateTime FromUtc,
    DateTime ToUtc,
    string Trigger,
    string TimeZoneId,
    ServerFacts Server,
    ReportSummary Summary,
    ResourceUsage Resources,
    IReadOnlyList<WorstMoment> Moments,
    IReadOnlyList<Finding> Findings,
    IReadOnlyList<IgnoredFinding> Ignored,
    SizingAdvice Sizing,
    Coverage Coverage,
    IReadOnlyList<NamedEntity> Names,
    TopActivity? Top = null,
    bool Anonymised = false);

/// <summary>What the report is about.</summary>
public sealed record ServerFacts(string Name, string? Os, int? LogicalCpus, long? RamBytes, IReadOnlyList<string> SqlServer, IReadOnlyList<string> Sites,
    string BusinessHours);

/// <summary>Section 1: the overall state and the top 3 things to do.</summary>
public sealed record ReportSummary(OverallState State, string Headline, IReadOnlyList<string> TopActions, int High, int Medium, int Low);

/// <summary>The busiest URLs (by server time) and the heaviest queries (by total duration) over the period, one line each.</summary>
public sealed record TopActivity(IReadOnlyList<string> Urls, IReadOnlyList<string> Queries);

/// <summary>Section 2: average / busy time (95th percentile) / peak, transfer per month, disks, charts.</summary>
public sealed record ResourceUsage(IReadOnlyList<UsageRow> Rows, TransferPerMonth? Transfer, IReadOnlyList<DiskUsage> Disks, IReadOnlyList<Chart> Charts);

/// <summary>One line of the resource table.</summary>
public sealed record UsageRow(string Name, string Unit, double Avg, double P95, double Peak);

/// <summary>Data moved per month: everything on the network, the web part (IIS) and the rest. <c>WebIncomplete</c>: some IIS sites do not log bytes, so the web part is a lower bound.</summary>
public sealed record TransferPerMonth(long TotalBytes, long? WebBytes, long? OtherBytes, bool WebIncomplete);

/// <summary>A volume: size, use, growth and when it fills up.</summary>
public sealed record DiskUsage(string Volume, long TotalBytes, long UsedBytes, double UsedPct, long? GrowthPerDayBytes, double? DaysUntilFull);

/// <summary>A small time chart: one line (average) and an optional band up to the maximum; <c>Guide</c> is a horizontal threshold line and <c>MarkFromUtc</c>–<c>MarkToUtc</c> a shaded span.</summary>
public sealed record Chart(string Title, string Unit, IReadOnlyList<ChartPoint> Points, double? Guide = null, DateTime? MarkFromUtc = null, DateTime? MarkToUtc = null);

/// <summary>One point of a <see cref="Chart"/>.</summary>
public sealed record ChartPoint(DateTime TimeUtc, double Avg, double Max);

/// <summary>Section 3: a bad moment (<c>Kind</c> is one of <see cref="MomentKinds"/>), what happened and what was running then (ranked).</summary>
public sealed record WorstMoment(string Kind, DateTime FromUtc, DateTime ToUtc, string Title, string WhatHappened, IReadOnlyList<RunningItem> Running, Chart? Chart);

/// <summary>Something that was running during a worst moment; <c>Kind</c> is "web", "sql", "job" or "log".</summary>
public sealed record RunningItem(string Kind, string Text);

/// <summary>Kinds of <see cref="WorstMoment"/>.</summary>
public static class MomentKinds
{
    /// <summary>A moment of kind "cpu".</summary>
    public const string CpuBurst = "cpu";
    /// <summary>A moment of kind "ple".</summary>
    public const string PageLifeDrop = "ple";
    /// <summary>A moment of kind "memory".</summary>
    public const string MemoryPressure = "memory";
    /// <summary>A moment of kind "disk".</summary>
    public const string DiskLatency = "disk";
}

/// <summary>Section 5: the server size needed, one line each with the reason.</summary>
public sealed record SizingAdvice(SizingLine? Cpu, SizingLine? Ram, SizingLine? Disk, SizingLine? Bandwidth);

/// <summary>A sizing recommendation and its one-line reason.</summary>
public sealed record SizingLine(string Recommendation, string Reason);

/// <summary>Section 6: the period, data gaps and the sources that could be read.</summary>
public sealed record Coverage(DateTime? DataFromUtc, DateTime? DataToUtc, IReadOnlyList<string> Gaps, IReadOnlyList<SourceStatus> Sources, IReadOnlyList<string> Notes);

/// <summary>Whether a check could run, and why not.</summary>
public sealed record SourceStatus(string Check, bool Available, string Detail);
