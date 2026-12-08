using System.Net.NetworkInformation;
using System.Text.Json;
using SysLense.Agent.Collection;
using SysLense.Agent.Collectors;
using SysLense.Agent.Tests.Support;
using SysLense.Contracts;
using SysLense.Contracts.Payloads;

namespace SysLense.Agent.Tests.Collectors;

public class PerfCountersCollectorTests
{
    private static readonly DateTime T0 = new(2025, 11, 25, 10, 29, 0, DateTimeKind.Utc);
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private sealed class FakeSource(Func<IReadOnlyList<CounterReading>> collect, Dictionary<string, string>? unavailable = null)
        : ICounterSource
    {
        public IReadOnlyDictionary<string, string> Unavailable { get; } = unavailable ?? [];
        public bool Disposed { get; private set; }
        public IReadOnlyList<CounterReading> Collect() => collect();
        public void Dispose() => Disposed = true;
    }

    private sealed class FakeFactory(Func<ICounterSource> create) : ICounterSourceFactory
    {
        public int Created { get; private set; }

        public ICounterSource Create(IReadOnlyList<CounterSpec> specs)
        {
            Created++;
            return create();
        }
    }

    private static CounterReading Cpu(string instance, double v) => new(CounterCatalog.ProcessorTime, instance, v);

    [Fact]
    public async Task StoresOneBatchPerCompletedMinute()
    {
        var values = new Queue<double>([20, 60, 40]);
        var store = new FakeBatchStore();
        var factory = new FakeFactory(() => new FakeSource(() =>
        {
            var v = values.Count > 0 ? values.Dequeue() : 10;
            return [Cpu("_Total", v), Cpu("0,0", v * 1.5), Cpu("0,1", v / 2)];
        }));
        var collector = new PerfCountersCollector(factory, store, TestOptions.Create());

        await collector.CollectAsync(new CollectorContext(T0.AddSeconds(5)), _ct);
        await collector.CollectAsync(new CollectorContext(T0.AddSeconds(10)), _ct);
        await collector.CollectAsync(new CollectorContext(T0.AddSeconds(15)), _ct);
        store.Batches.Should().BeEmpty("the minute is not complete yet");

        await collector.CollectAsync(new CollectorContext(T0.AddMinutes(1).AddSeconds(1)), _ct);

        var batch = store.Batches.Should().ContainSingle().Subject;
        batch.Kind.Should().Be(BatchKinds.PerfCounters);
        var payload = JsonSerializer.Deserialize(batch.PayloadJson, ContractsJsonContext.Default.MetricsPayload)!;
        var total = payload.Points.Single(p => p.Metric == MetricNames.CpuTotalPct);
        total.MinuteUtc.Should().Be(T0);
        total.Avg.Should().Be(40);
        total.Min.Should().Be(20);
        total.Max.Should().Be(60);
        payload.Points.Single(p => p.Metric == MetricNames.CpuCoreMaxPct).Max.Should().Be(90);
    }

    [Fact]
    public async Task UnavailableCounters_DegradeButDoNotFail()
    {
        var factory = new FakeFactory(() => new FakeSource(() => [Cpu("_Total", 5)],
            new Dictionary<string, string> { [@"\Paging File(_Total)\% Usage"] = "not available (PDH 0xC0000BB8)" }));
        var collector = new PerfCountersCollector(factory, new FakeBatchStore(), TestOptions.Create());
        var ctx = new CollectorContext(T0);

        await collector.CollectAsync(ctx, _ct);

        ctx.DegradedMessage.Should().Contain("Paging File");
    }

    [Fact]
    public async Task SourceFailure_Propagates_AndTheSourceIsRecreatedNextTime()
    {
        var fail = true;
        FakeSource? first = null;
        var factory = new FakeFactory(() =>
        {
            var s = new FakeSource(() => fail ? throw new InvalidOperationException("PDH broke") : [Cpu("_Total", 1)]);
            first ??= s;
            return s;
        });
        var collector = new PerfCountersCollector(factory, new FakeBatchStore(), TestOptions.Create());

        var act = () => collector.CollectAsync(new CollectorContext(T0), _ct);
        await act.Should().ThrowAsync<InvalidOperationException>();
        first!.Disposed.Should().BeTrue();

        fail = false;
        await collector.CollectAsync(new CollectorContext(T0.AddSeconds(5)), _ct);
        factory.Created.Should().Be(2);
    }

    [Fact]
    public async Task Flush_StoresThePartialMinute()
    {
        var store = new FakeBatchStore();
        var collector = new PerfCountersCollector(new FakeFactory(() => new FakeSource(() => [Cpu("_Total", 5)])), store,
            TestOptions.Create());
        await collector.CollectAsync(new CollectorContext(T0.AddSeconds(5)), _ct);

        await collector.FlushAsync(new CollectorContext(T0.AddSeconds(6)), _ct);

        store.Batches.Should().ContainSingle();
    }
}

public class NetworkCollectorTests
{
    private static readonly DateTime T0 = new(2025, 11, 25, 10, 0, 0, DateTimeKind.Utc);
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private sealed class FakeNetwork : INetworkSource
    {
        public List<AdapterCounters> Current { get; set; } = [];
        public IReadOnlyList<AdapterCounters> Read() => Current;
    }

    [Fact]
    public async Task ComputesExactMinuteTotals_HandlesResets_AndSkipsLoopback()
    {
        var net = new FakeNetwork();
        var store = new FakeBatchStore();
        var collector = new NetworkCollector(net, store, TestOptions.Create());

        async Task Tick(int seconds, long bytesIn, long bytesOut)
        {
            net.Current =
            [
                new("eth", "Ethernet", NetworkInterfaceType.Ethernet, bytesIn, bytesOut),
                new("lo", "Loopback", NetworkInterfaceType.Loopback, bytesIn * 10, bytesOut * 10),
            ];
            await collector.CollectAsync(new CollectorContext(T0.AddSeconds(seconds)), _ct);
        }

        await Tick(0, 1_000, 500);       // baseline
        await Tick(5, 6_000, 1_500);     // +5000 in, +1000 out
        await Tick(10, 300, 1_700);      // reset on "in": +300; +200 out
        await Tick(60, 400, 1_800);      // next minute: flushes minute 0

        var payload = JsonSerializer.Deserialize(store.Batches.Single().PayloadJson, ContractsJsonContext.Default.MetricsPayload)!;
        payload.Points.Should().OnlyContain(p => p.Instance == "Ethernet");
        var inbound = payload.Points.Single(p => p.Metric == MetricNames.NetBytesInPerSec);
        inbound.Sum.Should().Be(5_300);
        inbound.Max.Should().Be(1_000); // 5000 bytes / 5 s
        payload.Points.Single(p => p.Metric == MetricNames.NetBytesOutPerSec).Sum.Should().Be(1_200);
    }

    [Theory]
    [InlineData(NetworkInterfaceType.Loopback, false)]
    [InlineData(NetworkInterfaceType.Tunnel, false)]
    [InlineData(NetworkInterfaceType.Ethernet, true)]
    [InlineData(NetworkInterfaceType.Wireless80211, true)]
    public void AdapterFilter(NetworkInterfaceType type, bool included) =>
        NetworkCollector.IsIncluded(type).Should().Be(included);
}

public class OtherCollectorsTests
{
    private static readonly DateTime T0 = new(2025, 11, 25, 10, 0, 0, DateTimeKind.Utc);
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private sealed class FakeVolumes : IVolumeSource
    {
        public IReadOnlyList<VolumeSpace> Read(out IReadOnlyList<string> errors)
        {
            errors = ["E:\\: The device is not ready."];
            return [new VolumeSpace("C:\\", "OS", "NTFS", 100, 40)];
        }
    }

    private sealed class FakeHost : IHostInfoSource
    {
        public int LogicalProcessors => 8;

        public HostSnapshotPayload Read(DateTime nowUtc) => new(nowUtc, "WEB01", "Windows Server 2016 Datacenter", "10.0.14393.0",
            14393, 7000, "1607", "Xeon", 8, 32L << 30, nowUtc.AddDays(-3), 3 * 86400, "GMT Standard Time", 0, "0.1.0");
    }

    [Fact]
    public async Task DiskSpace_StoresVolumes_AndDegradesOnErrors()
    {
        var store = new FakeBatchStore();
        var ctx = new CollectorContext(T0);

        await new DiskSpaceCollector(new FakeVolumes(), store, TestOptions.Create()).CollectAsync(ctx, _ct);

        ctx.DegradedMessage.Should().Contain("E:");
        var payload = JsonSerializer.Deserialize(store.Batches.Single().PayloadJson, ContractsJsonContext.Default.DiskSpacePayload)!;
        payload.Volumes.Should().ContainSingle().Which.FreeBytes.Should().Be(40);
    }

    [Fact]
    public async Task HostSnapshot_IsStoredAsIs()
    {
        var store = new FakeBatchStore();

        await new HostSnapshotCollector(new FakeHost(), store, TestOptions.Create()).CollectAsync(new CollectorContext(T0), _ct);

        var payload = JsonSerializer.Deserialize(store.Batches.Single().PayloadJson, ContractsJsonContext.Default.HostSnapshotPayload)!;
        payload.OsBuild.Should().Be(14393);
        payload.TimeZoneId.Should().Be("GMT Standard Time");
    }

    [Fact]
    public void Collectors_AreIndependentlyConfigurable()
    {
        var options = TestOptions.Create(o =>
        {
            o.Collectors.Network.Enabled = false;
            o.Collectors.DiskSpace.IntervalSeconds = 120;
        });

        new NetworkCollector(new NetworkCollectorTestsAccessor(), new FakeBatchStore(), options).Enabled.Should().BeFalse();
        new DiskSpaceCollector(new FakeVolumes(), new FakeBatchStore(), options).Interval.Should().Be(TimeSpan.FromMinutes(2));
    }

    private sealed class NetworkCollectorTestsAccessor : INetworkSource
    {
        public IReadOnlyList<AdapterCounters> Read() => [];
    }
}
