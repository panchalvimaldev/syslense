using System.Net.NetworkInformation;
using SysLense.Agent.Collection;
using SysLense.Contracts.Payloads;

namespace SysLense.Agent.Collectors;

/// <summary>Reads performance counters. Implementations may be stateful (rate counters need two samples).</summary>
internal interface ICounterSource : IDisposable
{
    /// <summary>Counters that could not be added (path → reason), e.g. no page file configured.</summary>
    IReadOnlyDictionary<string, string> Unavailable { get; }

    IReadOnlyList<CounterReading> Collect();
}

/// <summary>Creates counter sources; a new source is created after a failure.</summary>
internal interface ICounterSourceFactory
{
    ICounterSource Create(IReadOnlyList<CounterSpec> specs);
}

/// <summary>Cumulative byte totals of one network adapter.</summary>
internal sealed record AdapterCounters(string Id, string Name, NetworkInterfaceType Type, long BytesIn, long BytesOut);

internal interface INetworkSource
{
    IReadOnlyList<AdapterCounters> Read();
}

internal interface IProcessSource
{
    /// <summary>Reads all processes. Fields that cannot be read (access denied) are null/zero.</summary>
    IReadOnlyList<ProcessReading> Read();
}

internal interface IVolumeSource
{
    IReadOnlyList<VolumeSpace> Read(out IReadOnlyList<string> errors);
}

internal interface IHostInfoSource
{
    HostSnapshotPayload Read(DateTime nowUtc);

    int LogicalProcessors { get; }
}
