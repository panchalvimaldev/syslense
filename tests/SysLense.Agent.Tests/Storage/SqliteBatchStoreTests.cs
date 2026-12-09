using SysLense.Agent.Storage;
using SysLense.Agent.Tests.Support;

namespace SysLense.Agent.Tests.Storage;

public sealed class SqliteBatchStoreTests : IDisposable
{
    private static readonly DateTime Now = new(2025, 11, 25, 12, 0, 0, DateTimeKind.Utc);
    private readonly TempDirectory _dir = new();
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private SqliteBatchStore NewStore(TimeSpan? retention = null, long maxBytes = 2L << 30) =>
        new(_dir.File("agent.db"), retention ?? TimeSpan.FromDays(14), maxBytes);

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task Append_ReturnsIncreasingCursors_AndReadPages()
    {
        using var store = NewStore();
        var c1 = await store.AppendAsync("a", Now, """{"n":1}""", _ct);
        var c2 = await store.AppendAsync("b", Now, """{"n":2}""", _ct);
        var c3 = await store.AppendAsync("a", Now, """{"n":3}""", _ct);

        c2.Should().BeGreaterThan(c1);
        c3.Should().BeGreaterThan(c2);

        var page1 = await store.ReadAsync(0, null, 2, _ct);
        page1.Items.Select(i => i.Cursor).Should().Equal(c1, c2);
        page1.HasMore.Should().BeTrue();
        page1.OldestAvailableCursor.Should().Be(c1);
        page1.LatestCursor.Should().Be(c3);

        var page2 = await store.ReadAsync(c2, null, 2, _ct);
        page2.Items.Should().ContainSingle().Which.PayloadJson.Should().Be("""{"n":3}""");
        page2.HasMore.Should().BeFalse();
    }

    [Fact]
    public async Task Read_FiltersByKind()
    {
        using var store = NewStore();
        await store.AppendAsync("perf.counters", Now, "{}", _ct);
        await store.AppendAsync("host.snapshot", Now, "{}", _ct);
        await store.AppendAsync("perf.network", Now, "{}", _ct);

        var page = await store.ReadAsync(0, ["perf.counters", "perf.network"], 100, _ct);

        page.Items.Select(i => i.Kind).Should().Equal("perf.counters", "perf.network");
    }

    [Fact]
    public async Task Read_PreservesCreatedUtc()
    {
        using var store = NewStore();
        var created = new DateTime(2025, 11, 25, 10, 29, 13, 456, DateTimeKind.Utc);
        await store.AppendAsync("a", created, "{}", _ct);

        var item = (await store.ReadAsync(0, null, 10, _ct)).Items.Single();

        item.CreatedUtc.Should().Be(created);
        item.CreatedUtc.Kind.Should().Be(DateTimeKind.Utc);
    }

    [Fact]
    public async Task Prune_ByAge_RemovesOldBatches_AndCursorsAreNeverReused()
    {
        using var store = NewStore(retention: TimeSpan.FromDays(14));
        await store.AppendAsync("a", Now.AddDays(-20), "{}", _ct);
        var last = await store.AppendAsync("a", Now.AddDays(-15), "{}", _ct);

        var result = await store.PruneAsync(Now, _ct);

        result.DeletedByAge.Should().Be(2);
        (await store.GetStatsAsync(_ct)).BatchCount.Should().Be(0);

        var next = await store.AppendAsync("a", Now, "{}", _ct);
        next.Should().Be(last + 1, "AUTOINCREMENT must not reuse cursors after deletion");

        var page = await store.ReadAsync(0, null, 10, _ct);
        page.OldestAvailableCursor.Should().Be(next, "a server that pulled up to cursor 0 can detect the gap");
    }

    [Fact]
    public async Task Prune_BySize_DeletesOldestUntilUnderTheCap()
    {
        const long cap = 256 * 1024;
        using var store = NewStore(maxBytes: cap);
        var payload = "{\"x\":\"" + new string('x', 1024) + "\"}";
        long lastCursor = 0;
        for (var i = 0; i < 600; i++)
        {
            lastCursor = await store.AppendAsync("a", Now, payload, _ct);
        }

        (await store.GetStatsAsync(_ct)).UsedBytes.Should().BeGreaterThan(cap);

        var result = await store.PruneAsync(Now, _ct);

        result.DeletedBySize.Should().BePositive();
        result.UsedBytesAfter.Should().BeLessThanOrEqualTo(cap);
        var stats = await store.GetStatsAsync(_ct);
        stats.LatestCursor.Should().Be(lastCursor);
        stats.OldestCursor.Should().BeGreaterThan(1, "the oldest batches go first");
        stats.BatchCount.Should().Be(lastCursor - stats.OldestCursor + 1);
    }

    [Fact]
    public async Task Stats_IncludeLastSuccessfulPull()
    {
        using var store = NewStore();
        await store.AppendAsync("a", Now, "{}", _ct);
        await store.AppendAuditAsync(new PullAuditEntry(Now.AddMinutes(-5), "127.0.0.1", "/v1/batches", 200, 1), _ct);
        await store.AppendAuditAsync(new PullAuditEntry(Now, "127.0.0.1", "/v1/batches", 401, 0), _ct);

        var stats = await store.GetStatsAsync(_ct);

        stats.BatchCount.Should().Be(1);
        stats.LastPullUtc.Should().Be(Now.AddMinutes(-5));
        stats.NewestBatchUtc.Should().Be(Now);
    }

    [Fact]
    public async Task EmptyStore_HasZeroCursors()
    {
        using var store = NewStore();

        var page = await store.ReadAsync(0, null, 10, _ct);

        page.Items.Should().BeEmpty();
        page.OldestAvailableCursor.Should().Be(0);
        page.LatestCursor.Should().Be(0);
    }

    [Fact]
    public async Task Reopen_KeepsData()
    {
        using (var store = NewStore())
        {
            await store.AppendAsync("a", Now, "{}", _ct);
        }

        using var reopened = NewStore();
        (await reopened.GetStatsAsync(_ct)).BatchCount.Should().Be(1);
    }

    [Fact]
    public async Task Commit_WritesBatchesAndState_Together()
    {
        using (var store = NewStore())
        {
            (await store.GetStateAsync("k", _ct)).Should().BeNull();
            await store.CommitAsync([new PendingBatch("iis.requests", Now, "{}"), new PendingBatch("iis.samples", Now, "{}")],
                new Dictionary<string, string> { ["k"] = "v1" }, _ct);
            await store.CommitAsync([], new Dictionary<string, string> { ["k"] = "v2", ["other"] = "x" }, _ct);
        }

        using var reopened = NewStore();
        (await reopened.GetStateAsync("k", _ct)).Should().Be("v2", "state survives a restart and is upserted");
        (await reopened.GetStateAsync("other", _ct)).Should().Be("x");
        (await reopened.ReadAsync(0, null, 10, _ct)).Items.Select(i => i.Kind).Should().Equal("iis.requests", "iis.samples");
    }
}
