using System.Globalization;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Options;
using SysLense.Server.Agents;
using SysLense.Server.Configuration;
using SysLense.Server.Storage;

namespace SysLense.Server.Ingest;

/// <summary>Outcome of one pull cycle for one agent.</summary>
internal sealed record PullResult(bool Success, int Batches, bool HasMore, string? Error);

/// <summary>
/// One pull cycle: read health, then page through new batches from the stored cursor, ingesting each page in its
/// own transaction. Detects pruned gaps and recreated agent buffers. Never throws for agent-side problems; the error
/// is recorded in the agent's state instead.
/// </summary>
internal sealed partial class AgentPuller(
    AgentClientFactory clients,
    DuckDbStore store,
    IOptionsMonitor<ServerOptions> options,
    TimeProvider time,
    ILogger<AgentPuller> logger)
{
    public async Task<PullResult> PullOnceAsync(AgentConfig agent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(agent);
        var now = time.GetUtcNow().UtcDateTime;
        try
        {
            var client = clients.Get(agent);
            var health = await client.GetHealthAsync(cancellationToken).ConfigureAwait(false);
            await store.UpdateHealthAsync(agent.Id, health, now, cancellationToken).ConfigureAwait(false);

            var cursor = (await store.GetAgentStateAsync(agent.Id, cancellationToken).ConfigureAwait(false))?.Cursor ?? 0;
            var ingest = options.CurrentValue.Ingest;
            var batches = 0;
            var hasMore = false;

            for (var pageNo = 0; pageNo < ingest.MaxPagesPerCycle; pageNo++)
            {
                var page = await client.GetBatchesAsync(cursor, ingest.PageSize, cancellationToken).ConfigureAwait(false);

                if (cursor > page.LatestCursor)
                {
                    // The agent's buffer was recreated (reinstall, purge): its cursors started again from 1.
                    await store.ResetCursorAsync(agent.Id, new IngestEvent(agent.Id, now, IngestEventKinds.AgentReset,
                        string.Create(CultureInfo.InvariantCulture,
                            $"Agent's latest cursor {page.LatestCursor} is below the stored cursor {cursor}; the agent buffer was recreated. Pulling from the start.")),
                        cancellationToken).ConfigureAwait(false);
                    LogAgentReset(logger, agent.Name, cursor, page.LatestCursor);
                    cursor = 0;
                    hasMore = true;
                    continue;
                }

                if (page.Items.Count > 0 && page.OldestAvailableCursor > cursor + 1)
                {
                    var e = cursor == 0
                        ? new IngestEvent(agent.Id, now, IngestEventKinds.InitialBackfill, string.Create(CultureInfo.InvariantCulture,
                            $"First pull starts at cursor {page.OldestAvailableCursor}; older agent data had already been pruned."))
                        : new IngestEvent(agent.Id, now, IngestEventKinds.Gap, string.Create(CultureInfo.InvariantCulture,
                            $"Batches {cursor + 1}..{page.OldestAvailableCursor - 1} were pruned on the agent before they could be pulled."));
                    await store.AddEventAsync(e, cancellationToken).ConfigureAwait(false);
                    if (cursor > 0)
                    {
                        LogGap(logger, agent.Name, cursor + 1, page.OldestAvailableCursor - 1);
                    }
                }

                var result = await store.IngestPageAsync(agent.Id, page, now, cancellationToken).ConfigureAwait(false);
                batches += result.Ingested + result.Unknown + result.Invalid;
                cursor = result.CursorAfter;
                hasMore = page.HasMore;
                if (!page.HasMore)
                {
                    break;
                }
            }

            await store.RecordAttemptAsync(agent.Id, now, null, cancellationToken).ConfigureAwait(false);
            if (batches > 0)
            {
                LogPulled(logger, agent.Name, batches, cursor, hasMore);
            }

            return new PullResult(true, batches, hasMore, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var message = Describe(ex);
            LogFailed(logger, agent.Name, message);
            try
            {
                await store.RecordAttemptAsync(agent.Id, now, message, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception storeEx) when (storeEx is not OutOfMemoryException and not OperationCanceledException)
            {
                LogStateWriteFailed(logger, storeEx, agent.Name);
            }

            return new PullResult(false, 0, false, message);
        }
    }

    /// <summary>Short, actionable description of a pull failure.</summary>
    internal static string Describe(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is AuthenticationException)
            {
                return "TLS handshake failed: the agent's certificate does not match the pinned thumbprint (or TLS is not available).";
            }
        }

        return ex switch
        {
            TaskCanceledException => "Request timed out.",
            HttpRequestException { StatusCode: null } h => $"Cannot reach agent: {h.Message}",
            HttpRequestException h => h.Message,
            CryptographicException => "The stored API key cannot be decrypted on this machine (DPAPI). Set it again with 'syslense-server agent set-key'.",
            JsonException or InvalidDataException => $"Agent sent an unreadable response: {ex.Message}",
            _ => $"{ex.GetType().Name}: {ex.Message}",
        };
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Pulled {Batches} batches from {Agent}; cursor {Cursor}, more pending: {HasMore}.")]
    private static partial void LogPulled(ILogger logger, string agent, int batches, long cursor, bool hasMore);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pull from {Agent} failed: {Message}")]
    private static partial void LogFailed(ILogger logger, string agent, string message);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent {Agent} pruned batches {From}..{To} before they were pulled (data gap).")]
    private static partial void LogGap(ILogger logger, string agent, long from, long to);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent {Agent} buffer was recreated (stored cursor {Cursor}, agent latest {Latest}); pulling from the start.")]
    private static partial void LogAgentReset(ILogger logger, string agent, long cursor, long latest);

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not record pull state for {Agent}.")]
    private static partial void LogStateWriteFailed(ILogger logger, Exception exception, string agent);
}
