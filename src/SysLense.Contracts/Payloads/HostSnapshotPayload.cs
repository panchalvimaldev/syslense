namespace SysLense.Contracts.Payloads;

/// <summary>Payload of <see cref="BatchKinds.HostSnapshot"/> batches: hardware and OS facts.</summary>
/// <param name="TimestampUtc">Snapshot time, UTC.</param>
/// <param name="MachineName">NetBIOS machine name.</param>
/// <param name="OsProductName">Registry ProductName, e.g. "Windows Server 2016 Datacenter".</param>
/// <param name="OsVersion">OS version string (major.minor.build.revision).</param>
/// <param name="OsBuild">Build number (e.g. 14393).</param>
/// <param name="OsUpdateRevision">Update build revision (UBR), if known.</param>
/// <param name="OsDisplayVersion">Display version / release id (e.g. "21H2"), if known.</param>
/// <param name="CpuModel">Processor name string.</param>
/// <param name="LogicalProcessors">Logical processors visible to the OS.</param>
/// <param name="TotalPhysicalMemoryBytes">Installed physical memory visible to the OS.</param>
/// <param name="LastBootUtc">Last boot time, UTC.</param>
/// <param name="UptimeSeconds">Seconds since boot.</param>
/// <param name="TimeZoneId">Server time zone id (Windows id).</param>
/// <param name="TimeZoneUtcOffsetMinutes">Current UTC offset of the server time zone, minutes.</param>
/// <param name="AgentVersion">Agent version.</param>
public sealed record HostSnapshotPayload(
    DateTime TimestampUtc,
    string MachineName,
    string OsProductName,
    string OsVersion,
    int OsBuild,
    int? OsUpdateRevision,
    string? OsDisplayVersion,
    string CpuModel,
    int LogicalProcessors,
    long TotalPhysicalMemoryBytes,
    DateTime LastBootUtc,
    long UptimeSeconds,
    string TimeZoneId,
    int TimeZoneUtcOffsetMinutes,
    string AgentVersion);
