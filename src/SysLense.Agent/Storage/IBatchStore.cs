using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace SysLense.Agent.Storage;

/// <summary>A stored batch with its raw JSON payload.</summary>
internal sealed record StoredBatch(long Cursor, string Kind, DateTime CreatedUtc, string PayloadJson);

/// <summary>A page of stored batches.</summary>
internal sealed record StoredBatchPage(
    IReadOnlyList<StoredBatch> Items,
    bool HasMore,
    long OldestAvailableCursor,
    long LatestCursor);

/// <summary>Size and range of the store.</summary>
internal sealed record StorageStats(
    long UsedBytes,
    long FileBytes,
    long BatchCount,
    long OldestCursor,
    long LatestCursor,
    DateTime? OldestBatchUtc,
    DateTime? NewestBatchUtc,
    DateTime? LastPullUtc);

/// <summary>Result of a prune pass.</summary>
internal sealed record PruneResult(long DeletedByAge, long DeletedBySize, long UsedBytesAfter);

/// <summary>One audited API request.</summary>
internal sealed record PullAuditEntry(
    DateTime TimestampUtc,
    string? RemoteAddress,
    string Path,
    int StatusCode,
    int Items);

/// <summary>The Agent's local buffer of batches (SPEC §5.7).</summary>
internal interface IBatchStore
{
    Task<long> AppendAsync(string kind, DateTime createdUtc, string payloadJson, CancellationToken cancellationToken);

    Task<StoredBatchPage> ReadAsync(long sinceCursor, IReadOnlyCollection<string>? kinds, int limit,
        CancellationToken cancellationToken);

    Task<StorageStats> GetStatsAsync(CancellationToken cancellationToken);

    Task<PruneResult> PruneAsync(DateTime nowUtc, CancellationToken cancellationToken);

    Task AppendAuditAsync(PullAuditEntry entry, CancellationToken cancellationToken);

    /// <summary>Reads a collector state value (e.g. a log tail position); null if never written.</summary>
    Task<string?> GetStateAsync(string key, CancellationToken cancellationToken);

    /// <summary>
    /// Appends <paramref name="batches"/> and writes <paramref name="state"/> in one transaction, so a collector's
    /// position advances exactly when the data read up to it is buffered (no loss, no duplicates on restart).
    /// </summary>
    Task CommitAsync(IReadOnlyList<PendingBatch> batches, IReadOnlyDictionary<string, string> state, CancellationToken cancellationToken);
}

/// <summary>A batch waiting to be appended by <see cref="IBatchStore.CommitAsync"/>.</summary>
internal sealed record PendingBatch(string Kind, DateTime CreatedUtc, string PayloadJson);

internal static class BatchStoreExtensions
{
    /// <summary>Serializes <paramref name="payload"/> with the contract JSON context and appends it.</summary>
    public static Task<long> AppendAsync<T>(this IBatchStore store, string kind, DateTime createdUtc, T payload,
        JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken) =>
        store.AppendAsync(kind, createdUtc, JsonSerializer.Serialize(payload, typeInfo), cancellationToken);
}
