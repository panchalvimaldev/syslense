using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using SysLense.Contracts;
using SysLense.Contracts.Payloads;
using SysLense.Core.Formatting;
using SysLense.Core.Timeline;
using SysLense.Core.Toolbox;
using SysLense.Server.Agents;
using SysLense.Server.Storage;

namespace SysLense.Server.Toolbox;

/// <summary>What every check reads from: the store, the clock and the local Agent's id (SPEC §2: one server).</summary>
internal sealed class ToolboxContext(DuckDbStore store, TimeProvider time)
{
    public DuckDbStore Store => store;

    private readonly string _agentId = LocalAgent.Id;

    public string AgentId => _agentId;

    public DateTime NowUtc => time.GetUtcNow().UtcDateTime;

    /// <summary>
    /// The window of a request: default the last 24 hours, at most 45 days (older start moved forward, with a note).
    /// Throws <see cref="ArgumentException"/> if <c>from</c> is not before <c>to</c>.
    /// </summary>
    public (TimeRange Range, IReadOnlyList<string> Notes) Window(CheckRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var to = AsUtc(request.ToUtc) ?? NowUtc;
        var from = AsUtc(request.FromUtc) ?? to - CheckLimits.DefaultWindow;
        if (from >= to)
        {
            throw new ArgumentException("The window's start must be before its end.", nameof(request));
        }

        if (to - from > CheckLimits.MaxWindow)
        {
            from = to - CheckLimits.MaxWindow;
            return (new TimeRange(from, to), [string.Create(CultureInfo.InvariantCulture, $"Window shortened to the last {CheckLimits.MaxWindow.TotalDays:0} days of the request.")]);
        }

        return (new TimeRange(from, to), []);
    }

    /// <summary>SQL Server instances the Agent has sent anything about, in name order.</summary>
    public Task<IReadOnlyList<string>> SqlInstancesAsync(CancellationToken ct) =>
        store.ReadAsync("""
            SELECT DISTINCT instance FROM sql_snapshots WHERE agent_id = $id AND instance <> ''
            UNION SELECT DISTINCT instance FROM sql_job_runs WHERE agent_id = $id
            UNION SELECT DISTINCT instance FROM sql_backups WHERE agent_id = $id
            ORDER BY 1;
            """, r => r.GetString(0), ct, ("id", AgentId));

    /// <summary>The per-minute averages of a metric (instances summed when <paramref name="instance"/> is null).</summary>
    public async Task<IReadOnlyList<MinuteValue>> MinutesAsync(string metric, string? instance, TimeRange range, CancellationToken ct) =>
        [.. (await store.GetSeriesAsync(AgentId, metric, instance, range, TimeSpan.FromMinutes(1), ct).ConfigureAwait(false))
            .Select(p => new MinuteValue(p.TimeUtc, p.Avg))];

    /// <summary>The per-minute points (average, minimum, maximum) of a metric.</summary>
    public Task<IReadOnlyList<SeriesPoint>> PointsAsync(string metric, string? instance, TimeRange range, CancellationToken ct) =>
        store.GetSeriesAsync(AgentId, metric, instance, range, TimeSpan.FromMinutes(1), ct);

    public Task<HostSnapshotPayload?> HostAsync(CancellationToken ct) => store.GetLatestHostSnapshotAsync(AgentId, ct);

    public Task<SqlConfigPayload?> SqlConfigAsync(string instance, CancellationToken ct) =>
        store.GetLatestSqlSnapshotAsync(AgentId, BatchKinds.SqlConfig, instance, null, ContractsJsonContext.Default.SqlConfigPayload, ct);

    private static DateTime? AsUtc(DateTime? value) => value switch
    {
        null => null,
        { Kind: DateTimeKind.Local } v => v.ToUniversalTime(),
        { } v => DateTime.SpecifyKind(v, DateTimeKind.Utc),
    };
}

/// <summary>A check that reads the store. Subclasses give the name, description, parameters and the read itself.</summary>
internal abstract class StoreCheck(ToolboxContext context) : ICheck
{
    protected ToolboxContext Context => context;

    public abstract string Name { get; }

    public abstract string Description { get; }

    public virtual IReadOnlyList<CheckParameter> Parameters => [CheckParameters.Window];

    public abstract Task<CheckResult> RunAsync(CheckRequest request, CancellationToken cancellationToken);

    protected CheckResult Ok(string summary, object data, IEnumerable<string>? notes = null) =>
        new(Name, true, null, summary, data, notes?.ToList() ?? []);

    protected CheckResult Unavailable(string reason) => CheckResult.Unavailable(Name, reason);

    /// <summary>"in the last 24 h" / "from … to …", for summaries.</summary>
    protected static string Describe(TimeRange range) =>
        string.Create(CultureInfo.InvariantCulture, $"{range.FromUtc:yyyy-MM-dd HH:mm} – {range.ToUtc:yyyy-MM-dd HH:mm} UTC");

    protected static string Gb(double bytes) => Units.Bytes(bytes);
}

/// <summary>Finds and runs checks. A check that fails or takes too long is reported as unavailable, never thrown.</summary>
internal sealed class ToolboxRunner(IEnumerable<ICheck> checks)
{
    /// <summary>Hard limit per run; checks are meant to finish in well under 10 s.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public IReadOnlyList<ICheck> Checks { get; } = [.. checks.OrderBy(c => c.Name, StringComparer.Ordinal)];

    public ICheck? Find(string? name) => Checks.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));

    public async Task<CheckResult> RunAsync(string name, CheckRequest request, CancellationToken cancellationToken)
    {
        var check = Find(name);
        if (check is null)
        {
            return CheckResult.Unavailable(name ?? string.Empty, $"There is no check named \"{name}\".");
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(Timeout);
        try
        {
            return await check.RunAsync(request ?? new CheckRequest(), cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return CheckResult.Unavailable(check.Name, $"The check took longer than {Timeout.TotalSeconds:0} s and was stopped.");
        }
        catch (ArgumentException ex)
        {
            return CheckResult.Unavailable(check.Name, ex.Message);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
        {
            return CheckResult.Unavailable(check.Name, $"The check failed: {ex.Message}");
        }
    }
}

/// <summary>Null-aware column reads for check queries.</summary>
internal static class ReaderExtensions
{
    public static string? Str(this DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    public static long? Long(this DbDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToInt64(r.GetValue(i), CultureInfo.InvariantCulture);

    public static double? Double(this DbDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToDouble(r.GetValue(i), CultureInfo.InvariantCulture);

    public static DateTime Utc(this DbDataReader r, int i) => DateTime.SpecifyKind(r.GetDateTime(i), DateTimeKind.Utc);

    public static DateTime? NUtc(this DbDataReader r, int i) => r.IsDBNull(i) ? null : r.Utc(i);
}

/// <summary>Registers the toolbox: the context, every check of SPEC §5 and the runner.</summary>
internal static class ToolboxRegistration
{
    public static IServiceCollection AddToolbox(this IServiceCollection services)
    {
        services.AddSingleton<ToolboxContext>();
        services.AddSingleton<ICheck, ServerOverviewCheck>();
        services.AddSingleton<ICheck, ResourceSummaryCheck>();
        services.AddSingleton<ICheck, FindSpikesCheck>();
        services.AddSingleton<ICheck, IisTrafficCheck>();
        services.AddSingleton<ICheck, IisRequestsWindowCheck>();
        services.AddSingleton<ICheck, IisScannersCheck>();
        services.AddSingleton<ICheck, IisConfigCheck>();
        services.AddSingleton<ICheck, SqlMemoryCheck>();
        services.AddSingleton<ICheck, SqlTopQueriesCheck>();
        services.AddSingleton<ICheck, SqlRunningSamplesCheck>();
        services.AddSingleton<ICheck, SqlJobsCheck>();
        services.AddSingleton<ICheck, SqlBackupsCheck>();
        services.AddSingleton<ICheck, SqlIndexUsageCheck>();
        services.AddSingleton<ICheck, SqlIndexMaintenanceCheck>();
        services.AddSingleton<ICheck, SqlHeapsCheck>();
        services.AddSingleton<ICheck, SqlConfigCheck>();
        services.AddSingleton<ICheck, WindowsEventsCheck>();
        services.AddSingleton<ICheck, ScheduledTasksCheck>();
        services.AddSingleton<ICheck, CustomLogCheck>();
        services.AddSingleton<ICheck, EndOfSupportCheck>();
        services.AddSingleton<ToolboxRunner>();
        return services;
    }
}

/// <summary>How check results are written as JSON (developer page, tests, later the report and "Copy for AI").</summary>
internal static class ToolboxJson
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string Serialize(CheckResult result) => JsonSerializer.Serialize(result, Options);
}

/// <summary>Whether the developer page /dev/toolbox is served: in Development, or when <c>Ui:DevToolbox</c> is on (off by default).</summary>
internal sealed record DevToolboxGate(bool Enabled)
{
    public const string Path = "/dev/toolbox";
}
