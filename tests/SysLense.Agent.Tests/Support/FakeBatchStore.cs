using SysLense.Agent.Storage;

namespace SysLense.Agent.Tests.Support;

/// <summary>Records appended batches in memory.</summary>
internal sealed class FakeBatchStore : IBatchStore
{
    public List<StoredBatch> Batches { get; } = [];

    public Task<long> AppendAsync(string kind, DateTime createdUtc, string payloadJson, CancellationToken cancellationToken)
    {
        lock (Batches)
        {
            Batches.Add(new StoredBatch(Batches.Count + 1, kind, createdUtc, payloadJson));
            return Task.FromResult((long)Batches.Count);
        }
    }

    public Task<StoredBatchPage> ReadAsync(long sinceCursor, IReadOnlyCollection<string>? kinds, int limit, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<StorageStats> GetStatsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<PruneResult> PruneAsync(DateTime nowUtc, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task AppendAuditAsync(PullAuditEntry entry, CancellationToken cancellationToken) => Task.CompletedTask;
}
