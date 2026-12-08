using System.Diagnostics;
using SysLense.Agent.Collection;

namespace SysLense.Agent.Collectors;

/// <summary>Runs every enabled collector in its own loop; a failing collector never stops the others.</summary>
internal sealed partial class CollectorRunner(
    IEnumerable<Collector> collectors,
    CollectorHealthRegistry health,
    TimeProvider time,
    ILogger<CollectorRunner> logger) : BackgroundService
{
    private static readonly TimeSpan s_flushTimeout = TimeSpan.FromSeconds(5);

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var all = collectors.ToList();
        foreach (var c in all)
        {
            health.Register(c.Name, c.Enabled);
        }

        return Task.WhenAll(all.Where(c => c.Enabled).Select(c => RunLoopAsync(c, stoppingToken)));
    }

    private async Task RunLoopAsync(Collector collector, CancellationToken stoppingToken)
    {
        // Leave the host's startup path immediately; collectors may block briefly (PDH, process enumeration).
        await Task.Yield();
        var failures = 0;

        while (!stoppingToken.IsCancellationRequested)
        {
            var started = Stopwatch.GetTimestamp();
            var context = new CollectorContext(time.GetUtcNow().UtcDateTime);
            try
            {
                await collector.CollectAsync(context, stoppingToken).ConfigureAwait(false);
                health.ReportSuccess(collector.Name, context.NowUtc, context.DegradedMessage);
                if (failures > 0)
                {
                    LogRecovered(logger, collector.Name, failures);
                }

                failures = 0;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                failures = health.ReportFailure(collector.Name, context.NowUtc, ex.Message).ConsecutiveFailures;
                LogFailed(logger, ex, collector.Name, failures);
            }

            var delay = Backoff.Compute(collector.Interval, failures);
            if (failures == 0)
            {
                // Keep a steady cadence: subtract the time the run took.
                delay -= Stopwatch.GetElapsedTime(started);
            }

            if (delay > TimeSpan.Zero)
            {
                try
                {
                    await Task.Delay(delay, time, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        await FlushAsync(collector).ConfigureAwait(false);
    }

    private async Task FlushAsync(Collector collector)
    {
        using var cts = new CancellationTokenSource(s_flushTimeout);
        try
        {
            await collector.FlushAsync(new CollectorContext(time.GetUtcNow().UtcDateTime), cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogFlushFailed(logger, ex, collector.Name);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Collector {Collector} failed ({Failures} consecutive); retrying with back-off.")]
    private static partial void LogFailed(ILogger logger, Exception exception, string collector, int failures);

    [LoggerMessage(Level = LogLevel.Information, Message = "Collector {Collector} recovered after {Failures} failures.")]
    private static partial void LogRecovered(ILogger logger, string collector, int failures);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Collector {Collector} could not flush on shutdown.")]
    private static partial void LogFlushFailed(ILogger logger, Exception exception, string collector);
}
