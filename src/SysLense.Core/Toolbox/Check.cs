namespace SysLense.Core.Toolbox;

/// <summary>What a check parameter holds, so a UI can offer the right input.</summary>
public enum CheckParameterKind
{
    /// <summary><see cref="CheckRequest.FromUtc"/> and <see cref="CheckRequest.ToUtc"/>.</summary>
    TimeRange,
    /// <summary>One of <see cref="CheckParameter.Choices"/>, in <see cref="CheckRequest.Metric"/>.</summary>
    Metric,
    /// <summary><see cref="CheckRequest.Top"/>: how many rows each list returns.</summary>
    Top,
    /// <summary><see cref="CheckRequest.Site"/>: an IIS site name or id.</summary>
    Site,
    /// <summary><see cref="CheckRequest.Database"/>.</summary>
    Database,
    /// <summary><see cref="CheckRequest.Table"/>.</summary>
    Table,
    /// <summary>One of <see cref="CheckParameter.Choices"/>, in <see cref="CheckRequest.By"/>.</summary>
    OrderBy,
    /// <summary><see cref="CheckRequest.Source"/>: a custom log source name.</summary>
    Source,
    /// <summary><see cref="CheckRequest.Threshold"/>: a number in the unit of the chosen metric.</summary>
    Threshold,
}

/// <summary>A parameter a check accepts.</summary>
public sealed record CheckParameter(string Name, CheckParameterKind Kind, bool Required, string Description, IReadOnlyList<string>? Choices = null);

/// <summary>
/// The parameters of one check run. Each check reads only the ones it declares; times are UTC. Missing times mean
/// the last 24 hours; a missing <see cref="Top"/> means <see cref="CheckLimits.DefaultTop"/>; a missing
/// <see cref="Threshold"/> means the check's own default.
/// </summary>
public sealed record CheckRequest(
    DateTime? FromUtc = null,
    DateTime? ToUtc = null,
    string? Metric = null,
    int? Top = null,
    string? Site = null,
    string? Database = null,
    string? Table = null,
    string? By = null,
    string? Source = null,
    double? Threshold = null);

/// <summary>Output caps shared by all checks (SPEC §5: output capped, top N).</summary>
public static class CheckLimits
{
    /// <summary>Rows per list when the request does not say.</summary>
    public const int DefaultTop = 10;
    /// <summary>Most rows per list.</summary>
    public const int MaxTop = 100;

    /// <summary>The longest window a check accepts: the retention period.</summary>
    public static readonly TimeSpan MaxWindow = TimeSpan.FromDays(45);

    /// <summary>The window when the request gives no times.</summary>
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromHours(24);

    /// <summary>The requested top N, clamped to 1..<see cref="MaxTop"/>.</summary>
    public static int Top(CheckRequest request) => Math.Clamp(request?.Top ?? DefaultTop, 1, MaxTop);
}

/// <summary>
/// The outcome of a check (SPEC §5): a structured result and a short text summary, or <see cref="Available"/> false
/// with the reason (no IIS, no SQL Server, no permission, no data in the window, …).
/// </summary>
/// <param name="Check">The check's name.</param>
/// <param name="Available">False when the source is missing; <paramref name="Reason"/> says why.</param>
/// <param name="Reason">Why the check could not run, or null.</param>
/// <param name="Summary">A few lines of plain text.</param>
/// <param name="Data">The structured result (a record per check), or null when unavailable.</param>
/// <param name="Notes">Caveats about the data, e.g. "capped at 10 rows" or "SQL Server instance X could not be read".</param>
public sealed record CheckResult(string Check, bool Available, string? Reason, string Summary, object? Data, IReadOnlyList<string> Notes)
{
    /// <summary>A result for a check that could not run, with the reason.</summary>
    public static CheckResult Unavailable(string check, string reason) => new(check, false, reason, reason, null, []);
}

/// <summary>A read-only check (SPEC §5). Checks never change the server, IIS or SQL Server.</summary>
public interface ICheck
{
    /// <summary>Stable snake_case name, e.g. <c>sql_memory</c>.</summary>
    string Name { get; }

    /// <summary>One sentence: what the check returns.</summary>
    string Description { get; }

    /// <summary>The parameters it reads.</summary>
    IReadOnlyList<CheckParameter> Parameters { get; }

    /// <summary>Runs the check. Missing sources give an unavailable result, not an exception.</summary>
    Task<CheckResult> RunAsync(CheckRequest request, CancellationToken cancellationToken);
}

/// <summary>Common parameter declarations.</summary>
public static class CheckParameters
{
    /// <summary>The time window.</summary>
    public static readonly CheckParameter Window = new("from, to", CheckParameterKind.TimeRange, false, "Time window (UTC); default the last 24 hours.");
    /// <summary>Rows per list.</summary>
    public static readonly CheckParameter Top = new("top", CheckParameterKind.Top, false, $"Rows per list (1–{CheckLimits.MaxTop}, default {CheckLimits.DefaultTop}).");
}
