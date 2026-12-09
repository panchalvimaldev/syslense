using Microsoft.Extensions.Options;
using SysLense.Core.Health;
using SysLense.Server.Configuration;

namespace SysLense.Server.Ingest;

/// <summary>
/// Runs the pull loop for the local Agent and reconciles it with configuration every few seconds, so installing the
/// Agent, rotating its key or changing settings take effect without a restart.
/// </summary>
internal sealed partial class PullScheduler(
    AgentPuller puller,
    IOptionsMonitor<ServerOptions> options,
    TimeProvider time,
    ILogger<PullScheduler> logger) : BackgroundService
{
    internal static readonly TimeSpan ReconcileInterval = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan CatchUpDelay = TimeSpan.FromSeconds(1);

    private readonly Dictionary<string, Loop> _loops = new(StringComparer.Ordinal);
    private string? _lastProblem;

    /// <summary>Ids of agents with a running loop (for tests and diagnostics): the local Agent, or none.</summary>
    internal IReadOnlyCollection<string> RunningAgentIds
    {
        get
        {
            lock (_loops)
            {
                return [.. _loops.Keys];
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                Reconcile(stoppingToken);
                await Task.Delay(ReconcileInterval, time, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down.
        }
        finally
        {
            List<Loop> loops;
            lock (_loops)
            {
                loops = [.. _loops.Values];
                _loops.Clear();
            }

            foreach (var l in loops)
            {
                await l.StopAsync().ConfigureAwait(false);
            }
        }
    }

    internal void Reconcile(CancellationToken stoppingToken)
    {
        ServerOptions current;
        try
        {
            current = options.CurrentValue;
        }
        catch (OptionsValidationException ex)
        {
            // A bad edit of server.json must not stop pulls from the agents that were already running.
            LogInvalidConfig(logger, ex.Message);
            return;
        }

        var local = Agents.LocalAgent.Resolve(current.Agent);
        if (local.Problem is not null && local.Problem != _lastProblem)
        {
            LogNotReady(logger, local.Problem);
        }

        _lastProblem = local.Problem;
        var desired = new Dictionary<string, (Configuration.AgentConfig Agent, string Fingerprint)>(StringComparer.Ordinal);
        if (local.CanPull)
        {
            desired[local.Agent.Id] = (local.Agent, Fingerprint(local.Agent, current));
        }

        List<Loop> toStop = [];
        lock (_loops)
        {
            foreach (var (id, loop) in _loops.ToList())
            {
                if (!desired.TryGetValue(id, out var d) || d.Fingerprint != loop.Fingerprint)
                {
                    toStop.Add(loop);
                    _loops.Remove(id);
                }
            }

            foreach (var (id, d) in desired)
            {
                if (!_loops.ContainsKey(id))
                {
                    var interval = TimeSpan.FromSeconds(d.Agent.PullIntervalSeconds ?? current.Ingest.DefaultPullIntervalSeconds);
                    var cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    _loops[id] = new Loop(d.Fingerprint, cts, RunAgentAsync(d.Agent, interval, cts.Token));
                    LogStarted(logger, d.Agent.Name, interval.TotalSeconds);
                }
            }
        }

        foreach (var l in toStop)
        {
            _ = l.StopAsync();
        }
    }

    private async Task RunAgentAsync(Configuration.AgentConfig agent, TimeSpan interval, CancellationToken cancellationToken)
    {
        await Task.Yield();
        var failures = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            TimeSpan delay;
            try
            {
                var result = await puller.PullOnceAsync(agent, cancellationToken).ConfigureAwait(false);
                failures = result.Success ? 0 : failures + 1;
                delay = !result.Success ? RetryPolicy.Delay(interval, failures)
                    : result.HasMore ? CatchUpDelay
                    : interval;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                failures++;
                delay = RetryPolicy.Delay(interval, failures);
                LogUnexpected(logger, ex, agent.Name);
            }

            try
            {
                await Task.Delay(delay, time, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private static string Fingerprint(Configuration.AgentConfig a, ServerOptions o) =>
        string.Join('|', a.Name, a.Url, a.CertificateThumbprint, a.ApiKeyProtected,
            a.PullIntervalSeconds ?? o.Ingest.DefaultPullIntervalSeconds, o.Ingest.PageSize, o.Ingest.MaxPagesPerCycle);

    private sealed record Loop(string Fingerprint, CancellationTokenSource Cts, Task Task)
    {
        public async Task StopAsync()
        {
            await Cts.CancelAsync().ConfigureAwait(false);
            try
            {
                await Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected.
            }
            finally
            {
                Cts.Dispose();
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Pulling from agent {Agent} every {Seconds} s.")]
    private static partial void LogStarted(ILogger logger, string agent, double seconds);

    [LoggerMessage(Level = LogLevel.Error, Message = "Configuration is invalid; agent settings not updated: {Message}")]
    private static partial void LogInvalidConfig(ILogger logger, string message);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Not importing from the local agent: {Problem}")]
    private static partial void LogNotReady(ILogger logger, string problem);

    [LoggerMessage(Level = LogLevel.Error, Message = "Unexpected error in the pull loop for {Agent}.")]
    private static partial void LogUnexpected(ILogger logger, Exception exception, string agent);
}
