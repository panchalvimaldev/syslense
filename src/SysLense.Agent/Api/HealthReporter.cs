using System.Diagnostics;
using Microsoft.Extensions.Options;
using SysLense.Agent.Collectors;
using SysLense.Agent.Configuration;
using SysLense.Agent.Storage;
using SysLense.Contracts;
using SysLense.Contracts.Api;
using SysLense.Contracts.Payloads;

namespace SysLense.Agent.Api;

/// <summary>Builds the <see cref="AgentHealth"/> document.</summary>
internal sealed class HealthReporter(
    CollectorHealthRegistry collectors,
    IBatchStore store,
    StorageHealthState storageState,
    IOptions<AgentOptions> options,
    TimeProvider time)
{
    public async Task<AgentHealth> GetAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var o = options.Value.Storage;
        var maxBytes = o.MaxSizeMb * 1024 * 1024;

        StorageHealth storage;
        try
        {
            var s = await store.GetStatsAsync(cancellationToken).ConfigureAwait(false);
            storage = new StorageHealth(storageState.LastError is null, s.UsedBytes, maxBytes, o.RetentionDays, s.BatchCount,
                s.OldestCursor, s.LatestCursor, s.OldestBatchUtc, storageState.LastError);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            storage = new StorageHealth(false, 0, maxBytes, o.RetentionDays, 0, 0, 0, null, ex.Message);
        }

        using var self = Process.GetCurrentProcess();
        var started = self.StartTime.ToUniversalTime();
        var wall = now - started;
        var cpu = wall > TimeSpan.Zero
            ? self.TotalProcessorTime.TotalSeconds / (wall.TotalSeconds * Environment.ProcessorCount) * 100
            : (double?)null;

        return new AgentHealth(
            Windows.WindowsHostInfoSource.AgentVersion,
            ContractVersion.Current,
            Environment.MachineName,
            TimeZoneInfo.Local.Id,
            started,
            now,
            collectors.Snapshot(),
            storage,
            new AgentFootprint(cpu is { } c ? Math.Round(c, 3) : null, self.PrivateMemorySize64, self.WorkingSet64));
    }
}
