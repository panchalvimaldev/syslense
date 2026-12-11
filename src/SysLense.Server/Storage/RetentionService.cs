using Microsoft.Extensions.Options;
using SysLense.Server.Configuration;

namespace SysLense.Server.Storage;

/// <summary>Applies retention (SPEC §4: 45 days by default, size-capped) periodically; first pass five minutes after start.</summary>
internal sealed partial class RetentionService(
    DuckDbStore store,
    IOptionsMonitor<ServerOptions> options,
    TimeProvider time,
    ILogger<RetentionService> logger) : BackgroundService
{
    /// <summary>Days never removed by the size cap, however small the cap.</summary>
    internal const int KeepDays = 1;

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
                var now = time.GetUtcNow().UtcDateTime;
                var result = await store.ApplyRetentionAsync(now, r.Days, r.Days, r.Days, r.Days, stoppingToken).ConfigureAwait(false);
                LogDone(logger, result.Metrics, result.RawSamples, result.Snapshots, result.UnknownBatches, result.Events);

                // Then the size cap (SPEC §4): the oldest days go first, the last day is always kept.
                var cap = await store.EnforceSizeCapAsync(now, r.MaxSizeMb * 1024L * 1024L, KeepDays, stoppingToken).ConfigureAwait(false);
                if (cap.DaysRemoved > 0)
                {
                    LogCapped(logger, cap.DaysRemoved, cap.UsedBytes / (1024 * 1024), r.MaxSizeMb);
                }

                if (cap.StillOver)
                {
                    LogStillOver(logger, cap.UsedBytes / (1024 * 1024), r.MaxSizeMb, KeepDays);
                }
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

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Size cap: removed the oldest {Days} day(s) of data; {UsedMb} MB used of {MaxMb} MB (SysLense:Retention:MaxSizeMb).")]
    private static partial void LogCapped(ILogger logger, int days, long usedMb, int maxMb);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "The data uses {UsedMb} MB, more than SysLense:Retention:MaxSizeMb ({MaxMb} MB), with only the last {KeepDays} day(s) left; raise the limit.")]
    private static partial void LogStillOver(ILogger logger, long usedMb, int maxMb, int keepDays);

    [LoggerMessage(Level = LogLevel.Error, Message = "Retention pass failed.")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
