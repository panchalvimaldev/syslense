using System.Text.Json;

namespace SysLense.Contracts.Api;

/// <summary>One stored batch as returned by <c>GET /v1/batches</c>.</summary>
/// <param name="Cursor">Monotonic, never-reused id of the batch.</param>
/// <param name="Kind">Batch kind, see <see cref="BatchKinds"/>.</param>
/// <param name="CreatedUtc">When the Agent stored the batch, UTC.</param>
/// <param name="Payload">The payload JSON; its shape depends on <paramref name="Kind"/>.</param>
public sealed record BatchItem(long Cursor, string Kind, DateTime CreatedUtc, JsonElement Payload);

/// <summary>Response of <c>GET /v1/batches?since=&lt;cursor&gt;&amp;kinds=…&amp;limit=…</c>.</summary>
/// <param name="Items">Batches with cursor &gt; <c>since</c>, oldest first.</param>
/// <param name="NextCursor">Pass as <c>since</c> for the next page. Equals <c>since</c> when there were no items.</param>
/// <param name="HasMore">True if more items are available right now.</param>
/// <param name="OldestAvailableCursor">
/// Smallest cursor still stored (0 if empty). If the caller's <c>since</c> + 1 is below this, data was pruned
/// before it could be pulled: a gap.
/// </param>
/// <param name="LatestCursor">Largest cursor ever assigned (0 if none).</param>
public sealed record BatchPage(
    IReadOnlyList<BatchItem> Items,
    long NextCursor,
    bool HasMore,
    long OldestAvailableCursor,
    long LatestCursor);
