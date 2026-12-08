using Microsoft.Extensions.Options;
using SysLense.Agent.Collection;
using SysLense.Agent.Configuration;
using SysLense.Agent.Storage;
using SysLense.Contracts;
using SysLense.Contracts.Payloads;

namespace SysLense.Agent.Collectors;

/// <summary>Top-N processes by CPU and private memory every minute, with w3wp → app pool mapping and the Agent's own footprint.</summary>
internal sealed class ProcessesCollector(
    IProcessSource source,
    IHostInfoSource host,
    IBatchStore store,
    IOptions<AgentOptions> options) : Collector
{
    private readonly ProcessCpuTracker _tracker = new();

    public override string Name => "perf.processes";

    public override TimeSpan Interval => TimeSpan.FromSeconds(options.Value.Collectors.Processes.IntervalSeconds);

    public override bool Enabled => options.Value.Collectors.Processes.Enabled;

    internal int SelfPid { get; init; } = Environment.ProcessId;

    public override async Task CollectAsync(CollectorContext context, CancellationToken cancellationToken)
    {
        var readings = source.Read();
        var withCpu = _tracker.Update(readings, context.NowUtc, host.LogicalProcessors);
        var payload = BuildPayload(withCpu, context.NowUtc, _tracker.LastIntervalSeconds,
            options.Value.Collectors.Processes.Top, SelfPid);

        await store.AppendAsync(BatchKinds.PerfProcesses, context.NowUtc, payload,
            ContractsJsonContext.Default.ProcessesPayload, cancellationToken).ConfigureAwait(false);
    }

    internal static ProcessesPayload BuildPayload(IReadOnlyList<ProcessCpu> processes, DateTime nowUtc,
        double intervalSeconds, int top, int selfPid)
    {
        // Pid 0 is the Idle pseudo-process: its "CPU" is idle time.
        var real = processes.Where(p => p.Reading.Pid != 0).ToList();

        var byCpu = real.Where(p => p.CpuPct is > 0)
            .OrderByDescending(p => p.CpuPct)
            .ThenBy(p => p.Reading.Pid)
            .Take(top)
            .Select(ToSample)
            .ToList();

        var byMemory = real.OrderByDescending(p => p.Reading.PrivateBytes)
            .ThenBy(p => p.Reading.Pid)
            .Take(top)
            .Select(ToSample)
            .ToList();

        var self = real.FirstOrDefault(p => p.Reading.Pid == selfPid);
        var agent = self is null
            ? new AgentFootprint(null, 0, 0)
            : new AgentFootprint(self.CpuPct is { } c ? Math.Round(c, 3) : null, self.Reading.PrivateBytes, self.Reading.WorkingSetBytes);

        return new ProcessesPayload(nowUtc, intervalSeconds, byCpu, byMemory, agent);
    }

    private static ProcessSample ToSample(ProcessCpu p) =>
        new(p.Reading.Pid, p.Reading.Name, p.Reading.AppPool, p.CpuPct is { } c ? Math.Round(c, 2) : null,
            p.Reading.PrivateBytes, p.Reading.WorkingSetBytes);
}
