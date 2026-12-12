using System.Globalization;
using System.Text.Json;

namespace SysLense.Core.HealthCheck;

/// <summary>
/// The result of one check as the rules see it: the check's JSON output (camelCase property names, as on the
/// developer page). Rules read only these outputs, so they can be tested without a store.
/// </summary>
public sealed record CheckOutput(string Name, bool Available, string? Reason, string Summary, JsonElement Data, IReadOnlyList<string> Notes)
{
    /// <summary>An output for a check that did not run or had nothing to say.</summary>
    public static CheckOutput Missing(string name, string reason) => new(name, false, reason, reason, default, []);
}

/// <summary>A window the health check looks at more closely (stage 2): a CPU burst, a page life drop, ….</summary>
/// <param name="Kind">One of <see cref="MomentKinds"/>.</param>
/// <param name="FromUtc">Start of the moment.</param>
/// <param name="ToUtc">End of the moment.</param>
/// <param name="Title">e.g. "CPU burst".</param>
/// <param name="WhatHappened">One sentence with the numbers.</param>
/// <param name="LookBackMinutes">How far before the start "what was running" looks (what ran just before a page life drop).</param>
/// <param name="Metric">The find_spikes metric to chart.</param>
/// <param name="Instance">The SQL Server instance, for page life drops.</param>
/// <param name="Score">Ranking: bigger is worse.</param>
public sealed record MomentWindow(string Kind, DateTime FromUtc, DateTime ToUtc, string Title, string WhatHappened, int LookBackMinutes, string Metric,
    string? Instance, double Score)
{
    /// <summary>Where the stage-2 checks look: the moment plus the look-back before it.</summary>
    public DateTime LookFromUtc => FromUtc.AddMinutes(-LookBackMinutes);
}

/// <summary>A moment with what the stage-2 checks found in it, and its chart.</summary>
public sealed record MomentData(MomentWindow Window, IReadOnlyDictionary<string, CheckOutput> Checks, Chart? Chart);

/// <summary>Everything the rules, the moments and sizing read.</summary>
public sealed class HealthContext
{
    /// <summary>A context for the period [<paramref name="fromUtc"/>, <paramref name="toUtc"/>).</summary>
    public HealthContext(DateTime fromUtc, DateTime toUtc, DateTime nowUtc, HealthSettings settings, TimeZoneInfo zone,
        IReadOnlyDictionary<string, CheckOutput> checks, IReadOnlyList<MomentData>? moments = null, IReadOnlyList<Chart>? charts = null)
    {
        FromUtc = fromUtc;
        ToUtc = toUtc;
        NowUtc = nowUtc;
        Settings = settings ?? throw new ArgumentNullException(nameof(settings));
        Zone = zone ?? TimeZoneInfo.Utc;
        Hours = settings.Hours;
        Checks = checks ?? throw new ArgumentNullException(nameof(checks));
        Moments = moments ?? [];
        Charts = charts ?? [];
    }

    /// <summary>Start of the period.</summary>
    public DateTime FromUtc { get; }

    /// <summary>End of the period.</summary>
    public DateTime ToUtc { get; }

    /// <summary>When the health check runs.</summary>
    public DateTime NowUtc { get; }

    /// <summary>Thresholds and business hours.</summary>
    public HealthSettings Settings { get; }

    /// <summary>Business hours, server local time.</summary>
    public BusinessHours Hours { get; }

    /// <summary>The server's time zone; times in the report are shown in it.</summary>
    public TimeZoneInfo Zone { get; }

    /// <summary>Stage-1 outputs by <see cref="CheckKeys"/>.</summary>
    public IReadOnlyDictionary<string, CheckOutput> Checks { get; }

    /// <summary>The worst moments with their stage-2 outputs.</summary>
    public IReadOnlyList<MomentData> Moments { get; }

    /// <summary>Hourly resource charts over the period.</summary>
    public IReadOnlyList<Chart> Charts { get; }

    /// <summary>Days in the period.</summary>
    public double Days => (ToUtc - FromUtc).TotalDays;

    /// <summary>The data of an available check, or null.</summary>
    public JsonElement? Data(string key) => Checks.TryGetValue(key, out var c) && c.Available && c.Data.ValueKind == JsonValueKind.Object ? c.Data : null;

    /// <summary>Server local time.</summary>
    public DateTime Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Zone);

    /// <summary>"Tue 2025-11-18 10:05", server local time.</summary>
    public string At(DateTime utc) => Local(utc).ToString("ddd yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    /// <summary>"10:05", server local time.</summary>
    public string Clock(DateTime utc) => Local(utc).ToString("HH:mm", CultureInfo.InvariantCulture);

    /// <summary>"Tue 2025-11-18 10:05–10:18", server local time.</summary>
    public string Span(DateTime fromUtc, DateTime toUtc) =>
        Local(fromUtc).Date == Local(toUtc).Date ? $"{At(fromUtc)}–{Clock(toUtc)}" : $"{At(fromUtc)} – {At(toUtc)}";

    /// <summary>How much of a UTC interval falls in business hours.</summary>
    public TimeSpan BusinessOverlap(DateTime fromUtc, DateTime toUtc) => Hours.Overlap(Local(fromUtc), Local(toUtc));

    /// <summary>The chart with this title, or null.</summary>
    public Chart? Chart(string title) => Charts.FirstOrDefault(c => c.Title == title);
}

/// <summary>The keys of the stage-1 outputs in <see cref="HealthContext.Checks"/>: the check name, plus the metric or source.</summary>
public static class CheckKeys
{
    /// <summary>The output of <c>server_overview</c>.</summary>
    public const string Overview = "server_overview";
    /// <summary>The output of <c>resource_summary</c>.</summary>
    public const string Resources = "resource_summary";
    /// <summary>The output of <c>find_spikes:cpu</c>.</summary>
    public const string SpikesCpu = "find_spikes:cpu";
    /// <summary>The output of <c>find_spikes:memory</c>.</summary>
    public const string SpikesMemory = "find_spikes:memory";
    /// <summary>The output of <c>find_spikes:ple</c>.</summary>
    public const string SpikesPle = "find_spikes:ple";
    /// <summary>The output of <c>find_spikes:disk_latency</c>.</summary>
    public const string SpikesDisk = "find_spikes:disk_latency";
    /// <summary>The output of <c>find_spikes:network</c>.</summary>
    public const string SpikesNetwork = "find_spikes:network";
    /// <summary>The output of <c>iis_traffic</c>.</summary>
    public const string IisTraffic = "iis_traffic";
    /// <summary>The output of <c>iis_requests_window</c>.</summary>
    public const string IisRequests = "iis_requests_window";
    /// <summary>The output of <c>iis_scanners</c>.</summary>
    public const string IisScanners = "iis_scanners";
    /// <summary>The output of <c>iis_config</c>.</summary>
    public const string IisConfig = "iis_config";
    /// <summary>The output of <c>sql_memory</c>.</summary>
    public const string SqlMemory = "sql_memory";
    /// <summary>The output of <c>sql_top_queries:duration</c>.</summary>
    public const string SqlTopDuration = "sql_top_queries:duration";
    /// <summary>The output of <c>sql_top_queries:cpu</c>.</summary>
    public const string SqlTopCpu = "sql_top_queries:cpu";
    /// <summary>The output of <c>sql_running_samples</c>.</summary>
    public const string SqlRunning = "sql_running_samples";
    /// <summary>The output of <c>sql_jobs</c>.</summary>
    public const string SqlJobs = "sql_jobs";
    /// <summary>The output of <c>sql_backups</c>.</summary>
    public const string SqlBackups = "sql_backups";
    /// <summary>The output of <c>sql_index_usage</c>.</summary>
    public const string SqlIndexUsage = "sql_index_usage";
    /// <summary>The output of <c>sql_index_maintenance</c>.</summary>
    public const string SqlMaintenance = "sql_index_maintenance";
    /// <summary>The output of <c>sql_heaps</c>.</summary>
    public const string SqlHeaps = "sql_heaps";
    /// <summary>The output of <c>sql_config</c>.</summary>
    public const string SqlConfig = "sql_config";
    /// <summary>The output of <c>windows_events</c>.</summary>
    public const string WindowsEvents = "windows_events";
    /// <summary>The output of <c>scheduled_tasks</c>.</summary>
    public const string ScheduledTasks = "scheduled_tasks";
    /// <summary>The output of <c>custom_log</c>.</summary>
    public const string CustomLogs = "custom_log";
    /// <summary>The output of <c>end_of_support</c>.</summary>
    public const string EndOfSupport = "end_of_support";

    /// <summary>The key of <c>custom_log</c> for one source.</summary>
    public static string CustomLog(string source) => "custom_log:" + source;
}

/// <summary>Null-tolerant reads of check JSON: a missing property or a wrong type gives null or an empty list.</summary>
public static class Json
{
    /// <summary>A property (camelCase name), or null.</summary>
    public static JsonElement? P(this JsonElement? e, string name) =>
        e is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;

    /// <summary>A property (camelCase name), or null.</summary>
    public static JsonElement? P(this JsonElement e, string name) => ((JsonElement?)e).P(name);

    /// <summary>The items of an array, or none.</summary>
    public static IEnumerable<JsonElement> A(this JsonElement? e) =>
        e is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray() : [];

    /// <summary>The items of an array property, or none.</summary>
    public static IEnumerable<JsonElement> A(this JsonElement e, string name) => e.P(name).A();

    /// <summary>A number, or null (also reads numbers written as strings, e.g. "NaN").</summary>
    public static double? N(this JsonElement? e) => e switch
    {
        { ValueKind: JsonValueKind.Number } n => n.GetDouble(),
        { ValueKind: JsonValueKind.String } s when double.TryParse(s.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d) => d,
        _ => null,
    };

    /// <summary>A number property, or null.</summary>
    public static double? N(this JsonElement e, string name) => e.P(name).N();

    /// <summary>A whole number property, or null.</summary>
    public static long? L(this JsonElement e, string name) => e.P(name).N() is { } d ? (long)Math.Round(d) : null;

    /// <summary>A string, or null (numbers and booleans as text).</summary>
    public static string? S(this JsonElement? e) => e switch
    {
        { ValueKind: JsonValueKind.String } s => s.GetString(),
        { ValueKind: JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False } x => x.GetRawText(),
        _ => null,
    };

    /// <summary>A string property, or null.</summary>
    public static string? S(this JsonElement e, string name) => e.P(name).S();

    /// <summary>A boolean property, or null.</summary>
    public static bool? B(this JsonElement e, string name) => e.P(name) switch
    {
        { ValueKind: JsonValueKind.True } => true,
        { ValueKind: JsonValueKind.False } => false,
        _ => null,
    };

    /// <summary>A UTC time property, or null.</summary>
    public static DateTime? T(this JsonElement e, string name) =>
        e.P(name) is { ValueKind: JsonValueKind.String } s && s.TryGetDateTime(out var t)
            ? t.Kind == DateTimeKind.Local ? t.ToUniversalTime() : DateTime.SpecifyKind(t, DateTimeKind.Utc)
            : null;

    /// <summary>Strings of an array property.</summary>
    public static IReadOnlyList<string> Strings(this JsonElement e, string name) => [.. e.A(name).Select(x => ((JsonElement?)x).S()).OfType<string>()];
}
