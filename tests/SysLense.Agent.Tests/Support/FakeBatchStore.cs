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

    public Dictionary<string, string> State { get; } = new(StringComparer.Ordinal);

    public int Commits { get; private set; }

    public Task<string?> GetStateAsync(string key, CancellationToken cancellationToken)
    {
        lock (Batches)
        {
            return Task.FromResult(State.TryGetValue(key, out var v) ? v : null);
        }
    }

    public Task CommitAsync(IReadOnlyList<PendingBatch> batches, IReadOnlyDictionary<string, string> state, CancellationToken cancellationToken)
    {
        lock (Batches)
        {
            Commits++;
            foreach (var b in batches)
            {
                Batches.Add(new StoredBatch(Batches.Count + 1, b.Kind, b.CreatedUtc, b.PayloadJson));
            }

            foreach (var (k, v) in state)
            {
                State[k] = v;
            }
        }

        return Task.CompletedTask;
    }
}
