using Microsoft.Extensions.Options;
using SysLense.Server.Configuration;

namespace SysLense.Server.Storage;

/// <summary>Applies retention (SPEC §4: 45 days by default) periodically; first pass five minutes after start.</summary>
internal sealed partial class RetentionService(
    DuckDbStore store,
    IOptionsMonitor<ServerOptions> options,
    TimeProvider time,
    ILogger<RetentionService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var delay = TimeSpan.FromMinutes(5);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(delay, time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            var r = options.CurrentValue.Retention;
            delay = TimeSpan.FromHours(r.IntervalHours);
            try
            {
                var result = await store.ApplyRetentionAsync(time.GetUtcNow().UtcDateTime, r.Days, r.Days, r.Days, r.Days, stoppingToken)
                    .ConfigureAwait(false);
                LogDone(logger, result.Metrics, result.RawSamples, result.Snapshots, result.UnknownBatches, result.Events);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogFailed(logger, ex);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Retention removed {Metrics} metric rows, {Raw} raw samples, {Snapshots} snapshots, {Unknown} unknown batches, {Events} events.")]
    private static partial void LogDone(ILogger logger, long metrics, long raw, long snapshots, long unknown, long events);

    [LoggerMessage(Level = LogLevel.Error, Message = "Retention pass failed.")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
