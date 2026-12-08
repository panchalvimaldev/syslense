namespace SysLense.Contracts.Payloads;

/// <summary>Size and free space of one fixed volume.</summary>
/// <param name="Name">Root path, e.g. <c>C:\</c>.</param>
/// <param name="Label">Volume label, may be empty.</param>
/// <param name="FileSystem">File system (NTFS, ReFS…).</param>
/// <param name="TotalBytes">Total size.</param>
/// <param name="FreeBytes">Free bytes available.</param>
public sealed record VolumeSpace(string Name, string Label, string FileSystem, long TotalBytes, long FreeBytes);

/// <summary>Payload of <see cref="BatchKinds.PerfDiskSpace"/> batches.</summary>
/// <param name="TimestampUtc">Sample time, UTC.</param>
/// <param name="Volumes">Fixed, ready volumes.</param>
public sealed record DiskSpacePayload(DateTime TimestampUtc, IReadOnlyList<VolumeSpace> Volumes);
