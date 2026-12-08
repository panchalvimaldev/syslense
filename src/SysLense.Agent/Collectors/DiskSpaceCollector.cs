using Microsoft.Extensions.Options;
using SysLense.Agent.Configuration;
using SysLense.Agent.Storage;
using SysLense.Contracts;
using SysLense.Contracts.Payloads;

namespace SysLense.Agent.Collectors;

/// <summary>Free space of fixed volumes (default every 15 minutes).</summary>
internal sealed class DiskSpaceCollector(IVolumeSource source, IBatchStore store, IOptions<AgentOptions> options) : Collector
{
    public override string Name => "perf.diskspace";

    public override TimeSpan Interval => TimeSpan.FromSeconds(options.Value.Collectors.DiskSpace.IntervalSeconds);

    public override bool Enabled => options.Value.Collectors.DiskSpace.Enabled;

    public override async Task CollectAsync(CollectorContext context, CancellationToken cancellationToken)
    {
        var volumes = source.Read(out var errors);
        foreach (var e in errors)
        {
            context.ReportDegraded(e);
        }

        await store.AppendAsync(BatchKinds.PerfDiskSpace, context.NowUtc, new DiskSpacePayload(context.NowUtc, volumes),
            ContractsJsonContext.Default.DiskSpacePayload, cancellationToken).ConfigureAwait(false);
    }
}
