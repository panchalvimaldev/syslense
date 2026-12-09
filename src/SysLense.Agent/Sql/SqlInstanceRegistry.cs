using System.Data.Common;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using SysLense.Agent.Configuration;
using SysLense.Contracts.Payloads;

namespace SysLense.Agent.Sql;

/// <summary>
/// Shared by the SQL collectors: resolves configured and discovered instances (rediscovering every 10 minutes),
/// caches each instance's probe (identity, permissions, readable databases) and keeps its connection status.
/// Thread-safe: collectors run concurrently.
/// </summary>
internal sealed class SqlInstanceRegistry(ISqlReader reader, ISqlDiscovery discovery, IOptions<AgentOptions> options)
{
    private static readonly TimeSpan s_rediscover = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan s_reprobe = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan s_retryFailed = TimeSpan.FromMinutes(1);

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<SqlInstanceTarget>? _targets;
    private DateTime _targetsUtc;

    /// <summary>All configured and discovered instances, including ones that cannot be connected to.</summary>
    public IReadOnlyList<SqlInstanceTarget> Targets(DateTime nowUtc)
    {
        lock (_lock)
        {
            if (_targets is null || nowUtc - _targetsUtc >= s_rediscover)
            {
                IReadOnlyList<DiscoveredInstance> found;
                try
                {
                    found = options.Value.Collectors.Sql.AutoDiscover ? discovery.Discover() : [];
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
                {
                    found = [];
                }

                _targets = SqlTarget.Resolve(options.Value.Collectors.Sql, new Fixed(found));
                _targetsUtc = nowUtc;
            }

            return _targets;
        }
    }

    /// <summary>
    /// The instance's probe, re-run every 10 minutes (every minute after a failure). Returns null when the instance
    /// cannot be used; the reason is in <see cref="Statuses"/>.
    /// </summary>
    public async Task<SqlProbe?> ProbeAsync(SqlInstanceTarget target, DateTime nowUtc, CancellationToken cancellationToken)
    {
        Entry entry;
        lock (_lock)
        {
            if (!_entries.TryGetValue(target.Name, out entry!))
            {
                _entries[target.Name] = entry = new Entry();
            }

            if (entry.Probe is not null && nowUtc - entry.ProbedUtc < s_reprobe)
            {
                return entry.Probe;
            }

            if (entry.Error is not null && nowUtc - entry.ProbedUtc < s_retryFailed)
            {
                return null;
            }
        }

        if (target.Problem is not null)
        {
            Record(entry, nowUtc, null, target.Problem);
            return null;
        }

        try
        {
            var probe = await reader.ProbeAsync(target, cancellationToken).ConfigureAwait(false);
            Record(entry, nowUtc, probe, null);
            return probe;
        }
        catch (Exception ex) when (IsSqlFailure(ex))
        {
            Record(entry, nowUtc, null, Describe(ex));
            return null;
        }
    }

    /// <summary>Records a failure seen while collecting, so the next use re-probes (and the status shows it).</summary>
    public void ReportFailure(SqlInstanceTarget target, DateTime nowUtc, Exception ex)
    {
        lock (_lock)
        {
            if (!_entries.TryGetValue(target.Name, out var entry))
            {
                _entries[target.Name] = entry = new Entry();
            }

            entry.Probe = null;
            entry.Error = Describe(ex);
            entry.ProbedUtc = nowUtc;
        }
    }

    /// <summary>Status of every instance, for the <c>sql.status</c> batch.</summary>
    public IReadOnlyList<SqlInstanceStatus> Statuses(DateTime nowUtc)
    {
        var targets = Targets(nowUtc);
        lock (_lock)
        {
            return targets.Select(t =>
            {
                var e = _entries.GetValueOrDefault(t.Name);
                var p = e?.Probe;
                return new SqlInstanceStatus(t.Name, t.Server, t.Configured, p is not null, t.Options.Authentication, p?.LoginName ?? e?.LastLogin,
                    p?.Version ?? e?.LastVersion, p is null ? e?.Error ?? t.Problem : null, p?.MissingPermissions ?? [], p?.DatabasesWithoutAccess ?? []);
            }).ToList();
        }
    }

    /// <summary>Failures that mean "this instance cannot be read right now" (not bugs).</summary>
    public static bool IsSqlFailure(Exception ex) => ex is DbException or InvalidOperationException or TimeoutException or IOException
        or UnauthorizedAccessException or CryptographicException or FormatException;

    /// <summary>A short, secret-free description of a connection or query failure.</summary>
    public static string Describe(Exception ex)
    {
        var message = ex.Message.ReplaceLineEndings(" ");
        if (ex is Microsoft.Data.SqlClient.SqlException sql)
        {
            message = $"SQL error {sql.Number}: {message}";
            if (sql.Number == 18456)
            {
                message += " Create the read-only login with 'syslense-agent sql-setup'.";
            }
        }
        else if (ex is CryptographicException)
        {
            message = "The stored SQL password cannot be decrypted on this machine; set it again with 'syslense-agent sql-add'.";
        }

        return message.Length <= 500 ? message : message[..500];
    }

    private void Record(Entry entry, DateTime nowUtc, SqlProbe? probe, string? error)
    {
        lock (_lock)
        {
            entry.Probe = probe;
            entry.Error = error;
            entry.ProbedUtc = nowUtc;
            if (probe is not null)
            {
                entry.LastLogin = probe.LoginName;
                entry.LastVersion = probe.Version;
            }
        }
    }

    private sealed class Entry
    {
        public SqlProbe? Probe { get; set; }
        public string? Error { get; set; }
        public DateTime ProbedUtc { get; set; }
        public string? LastLogin { get; set; }
        public string? LastVersion { get; set; }
    }

    private sealed class Fixed(IReadOnlyList<DiscoveredInstance> found) : ISqlDiscovery
    {
        public IReadOnlyList<DiscoveredInstance> Discover() => found;
    }
}
