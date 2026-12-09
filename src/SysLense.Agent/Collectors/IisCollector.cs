using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Options;
using SysLense.Agent.Configuration;
using SysLense.Agent.Iis;
using SysLense.Agent.Storage;
using SysLense.Contracts;
using SysLense.Contracts.Payloads;

namespace SysLense.Agent.Collectors;

/// <summary>
/// IIS log collector (SPEC §5.2): discovers sites from applicationHost.config, tails each site's W3C logs and
/// buffers per-minute aggregates, busiest clients, raw samples and a sites/configuration snapshot. Each run commits
/// the data and every site's new tail position in one transaction, so a restart neither loses nor repeats lines.
/// No IIS is normal (nothing to collect, not an error).
/// </summary>
internal sealed class IisCollector(IBatchStore store, IOptions<AgentOptions> options) : Collector
{
    internal const string SaltStateKey = "iis.ip-salt";
    internal static string TailStateKey(int siteId) => "iis.tail." + siteId.ToString(CultureInfo.InvariantCulture);

    private readonly Dictionary<int, SiteLogTail> _tails = [];
    private IisRedactor? _redactor;
    private string? _lastSitesSignature;
    private DateTime _lastSitesUtc;

    private IisCollectorOptions Options => options.Value.Collectors.Iis;

    public override string Name => "iis.logs";

    public override TimeSpan Interval => TimeSpan.FromSeconds(Options.IntervalSeconds);

    public override bool Enabled => Options.Enabled;

    public override async Task CollectAsync(CollectorContext context, CancellationToken cancellationToken)
    {
        var o = Options;
        var state = new Dictionary<string, string>(StringComparer.Ordinal);
        _redactor ??= await CreateRedactorAsync(o, state, cancellationToken).ConfigureAwait(false);

        var (sites, installed, configProblem) = LoadSites(o);
        if (configProblem is not null)
        {
            context.ReportDegraded(configProblem);
        }

        // Start tails for new sites (resuming persisted positions); drop tails of removed or moved sites.
        foreach (var site in sites.Where(s => s.LogDirectory is not null))
        {
            if (_tails.TryGetValue(site.Id, out var existing) && string.Equals(existing.Directory, site.LogDirectory, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var saved = existing is null ? await LoadTailStateAsync(site.Id, cancellationToken).ConfigureAwait(false) : null;
            _tails[site.Id] = new SiteLogTail(site.Id, site.LogDirectory!, saved, Limits(o), _redactor);
        }

        foreach (var id in _tails.Keys.Where(id => !sites.Any(s => s.Id == id && s.LogDirectory is not null)).ToList())
        {
            _tails.Remove(id);
        }

        var (output, problems) = RunTails(context.NowUtc, o, state);
        foreach (var p in problems)
        {
            context.ReportDegraded(p);
        }

        var batches = ToBatches(output, context.NowUtc);
        var sitesPayload = new IisSitesPayload(context.NowUtc, installed,
            sites.Select(s => SiteLogTail.Describe(s, _tails.GetValueOrDefault(s.Id), null)).ToList(), configProblem);
        var signature = Signature(sitesPayload);
        if (signature != _lastSitesSignature || context.NowUtc - _lastSitesUtc >= TimeSpan.FromMinutes(o.SitesIntervalMinutes))
        {
            batches.Add(Pending(BatchKinds.IisSites, context.NowUtc, sitesPayload, ContractsJsonContext.Default.IisSitesPayload));
            _lastSitesSignature = signature;
            _lastSitesUtc = context.NowUtc;
        }

        await store.CommitAsync(batches, state, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>On shutdown, emit open minutes too (they may be partial; the Server merges by minute).</summary>
    public override async Task FlushAsync(CollectorContext context, CancellationToken cancellationToken)
    {
        var state = new Dictionary<string, string>(StringComparer.Ordinal);
        var parts = new List<IisFlushResult>();
        foreach (var tail in _tails.Values)
        {
            var (output, tailState) = tail.FlushAll(context.NowUtc);
            parts.Add(output);
            state[TailStateKey(tail.SiteId)] = JsonSerializer.Serialize(tailState, AgentStateJsonContext.Default.IisTailState);
        }

        var merged = new IisFlushResult(parts.SelectMany(p => p.Requests).ToList(), parts.SelectMany(p => p.Clients).ToList(),
            parts.SelectMany(p => p.Samples).ToList());
        await store.CommitAsync(ToBatches(merged, context.NowUtc), state, cancellationToken).ConfigureAwait(false);
    }

    private (IisFlushResult Output, List<string> Problems) RunTails(DateTime nowUtc, IisCollectorOptions o, Dictionary<string, string> state)
    {
        var problems = new List<string>();
        var parts = new List<IisFlushResult>();
        var perSite = Math.Max(1000, o.MaxLinesPerRun / Math.Max(1, _tails.Count));
        foreach (var tail in _tails.Values)
        {
            TailPassResult pass;
            try
            {
                pass = tail.Process(nowUtc, TimeSpan.FromHours(o.BackfillHours), TimeSpan.FromSeconds(o.FlushDelaySeconds), perSite, long.MaxValue);
            }
            catch (UnauthorizedAccessException ex)
            {
                problems.Add($"Site {tail.SiteId}: access denied to {tail.Directory} ({ex.Message}).");
                continue;
            }

            parts.Add(pass.Output);
            state[TailStateKey(tail.SiteId)] = JsonSerializer.Serialize(pass.State, AgentStateJsonContext.Default.IisTailState);
            if (pass.Degraded && pass.Problem is not null)
            {
                problems.Add($"Site {tail.SiteId}: {pass.Problem}");
            }
        }

        return (new IisFlushResult(parts.SelectMany(p => p.Requests).ToList(), parts.SelectMany(p => p.Clients).ToList(),
            parts.SelectMany(p => p.Samples).ToList()), problems);
    }

    private static (IReadOnlyList<IisSiteConfig> Sites, bool Installed, string? Problem) LoadSites(IisCollectorOptions o)
    {
        var path = Environment.ExpandEnvironmentVariables(o.ConfigPath);
        if (!File.Exists(path))
        {
            return ([], false, null);
        }

        try
        {
            return (IisConfigReader.Parse(File.ReadAllText(path), Environment.ExpandEnvironmentVariables), true, null);
        }
        catch (UnauthorizedAccessException)
        {
            return ([], true, $"Access denied reading {path}; the agent service must run as LocalSystem (or an administrator).");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            return ([], true, $"Could not read {path}: {ex.Message}");
        }
    }

    private async Task<IisTailState?> LoadTailStateAsync(int siteId, CancellationToken cancellationToken)
    {
        var json = await store.GetStateAsync(TailStateKey(siteId), cancellationToken).ConfigureAwait(false);
        if (json is null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(json, AgentStateJsonContext.Default.IisTailState);
        }
        catch (JsonException)
        {
            return null; // Unreadable state: start fresh (with the backfill window).
        }
    }

    private async Task<IisRedactor> CreateRedactorAsync(IisCollectorOptions o, Dictionary<string, string> state, CancellationToken cancellationToken)
    {
        byte[]? salt = null;
        if (o.HashClientIps)
        {
            var saved = await store.GetStateAsync(SaltStateKey, cancellationToken).ConfigureAwait(false);
            if (saved is not null)
            {
                salt = Convert.FromBase64String(saved);
            }
            else
            {
                // Per-install salt: hashes are stable for this agent but cannot be matched across installs.
                salt = RandomNumberGenerator.GetBytes(32);
                state[SaltStateKey] = Convert.ToBase64String(salt);
            }
        }

        return new IisRedactor(o.QueryStringAllowList, o.IncludeUserNames, salt);
    }

    private static IisAggregationLimits Limits(IisCollectorOptions o) => new(
        o.SlowRequestMs, o.SlowestPerMinute, o.MaxErrorSamplesPerMinute, o.MaxSlowSamplesPerMinute, o.MaxUrlsPerMinute, o.MaxClientsPerMinute);

    private static List<PendingBatch> ToBatches(IisFlushResult output, DateTime nowUtc)
    {
        var batches = new List<PendingBatch>();
        if (output.Requests.Count > 0)
        {
            batches.Add(Pending(BatchKinds.IisRequests, nowUtc, new IisRequestsPayload(output.Requests), ContractsJsonContext.Default.IisRequestsPayload));
        }

        if (output.Clients.Count > 0)
        {
            batches.Add(Pending(BatchKinds.IisClients, nowUtc, new IisClientsPayload(output.Clients), ContractsJsonContext.Default.IisClientsPayload));
        }

        if (output.Samples.Count > 0)
        {
            batches.Add(Pending(BatchKinds.IisSamples, nowUtc, new IisSamplesPayload(output.Samples), ContractsJsonContext.Default.IisSamplesPayload));
        }

        return batches;
    }

    private static PendingBatch Pending<T>(string kind, DateTime nowUtc, T payload, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) =>
        new(kind, nowUtc, JsonSerializer.Serialize(payload, type));

    /// <summary>What makes a sites snapshot worth re-sending (ignores counters that change every run).</summary>
    private static string Signature(IisSitesPayload p) => string.Join('\n',
        [p.IisInstalled.ToString(), p.Problem ?? string.Empty, .. p.Sites.Select(s => string.Join('|',
            s.SiteId, s.Name, s.LogDirectory, s.LogFormat, s.LoggingEnabled, string.Join(',', s.ConfiguredFields),
            string.Join(',', s.ObservedFields), s.CurrentFile, s.Problem))]);
}
