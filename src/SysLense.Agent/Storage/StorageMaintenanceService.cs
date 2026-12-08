using Microsoft.Extensions.Options;
using SysLense.Agent.Configuration;

namespace SysLense.Agent.Storage;

/// <summary>Runs retention and size-cap pruning periodically (first pass one minute after start).</summary>
internal sealed partial class StorageMaintenanceService(
    IBatchStore store,
    StorageHealthState health,
    IOptions<AgentOptions> options,
    TimeProvider time,
    ILogger<StorageMaintenanceService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromMinutes(options.Value.Storage.MaintenanceIntervalMinutes);
        var delay = TimeSpan.FromMinutes(1);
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

            delay = interval;
            try
            {
                var result = await store.PruneAsync(time.GetUtcNow().UtcDateTime, stoppingToken).ConfigureAwait(false);
                health.ReportOk();
                if (result.DeletedByAge + result.DeletedBySize > 0)
                {
                    LogPruned(logger, result.DeletedByAge, result.DeletedBySize, result.UsedBytesAfter);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                health.ReportError(ex.Message);
                LogFailed(logger, ex);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Pruned {ByAge} batches by age and {BySize} by size cap; {UsedBytes} bytes in use.")]
    private static partial void LogPruned(ILogger logger, long byAge, long bySize, long usedBytes);

    [LoggerMessage(Level = LogLevel.Error, Message = "Storage maintenance failed.")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}

/// <summary>Last storage error, surfaced in /v1/health.</summary>
internal sealed class StorageHealthState
{
    private volatile string? _lastError;

    public string? LastError => _lastError;

    public void ReportOk() => _lastError = null;

    public void ReportError(string message) => _lastError = message;
}
