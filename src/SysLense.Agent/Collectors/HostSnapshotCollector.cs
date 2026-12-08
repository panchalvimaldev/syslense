using Microsoft.Extensions.Options;
using SysLense.Agent.Configuration;
using SysLense.Agent.Storage;
using SysLense.Contracts;

namespace SysLense.Agent.Collectors;

/// <summary>Hardware / OS snapshot (default hourly, and at start).</summary>
internal sealed class HostSnapshotCollector(IHostInfoSource source, IBatchStore store, IOptions<AgentOptions> options) : Collector
{
    public override string Name => "host.snapshot";

    public override TimeSpan Interval => TimeSpan.FromSeconds(options.Value.Collectors.HostSnapshot.IntervalSeconds);

    public override bool Enabled => options.Value.Collectors.HostSnapshot.Enabled;

    public override Task CollectAsync(CollectorContext context, CancellationToken cancellationToken) =>
        store.AppendAsync(BatchKinds.HostSnapshot, context.NowUtc, source.Read(context.NowUtc),
            ContractsJsonContext.Default.HostSnapshotPayload, cancellationToken);
}
