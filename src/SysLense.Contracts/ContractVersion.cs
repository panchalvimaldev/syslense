namespace SysLense.Contracts;

/// <summary>
/// Version of the wire contract between the Agent pull API and the Server ingest.
/// Bump <see cref="Current"/> on any breaking DTO change; the Server rejects agents it cannot read.
/// </summary>
public static class ContractVersion
{
    /// <summary>The contract version produced by this build.</summary>
    public const int Current = 1;

    /// <summary>The URL path prefix of the Agent pull API for this contract version.</summary>
    public const string ApiPrefix = "/v1";
}
