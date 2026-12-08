using System.Text.Json.Serialization;
using SysLense.Contracts.Api;
using SysLense.Contracts.Payloads;

namespace SysLense.Contracts;

/// <summary>
/// Source-generated System.Text.Json metadata for every contract type (camelCase, enums as strings).
/// Agent and Server must both use this context so the wire format is identical and reflection-free.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(MetricsPayload))]
[JsonSerializable(typeof(ProcessesPayload))]
[JsonSerializable(typeof(DiskSpacePayload))]
[JsonSerializable(typeof(HostSnapshotPayload))]
[JsonSerializable(typeof(BatchPage))]
[JsonSerializable(typeof(AgentHealth))]
public sealed partial class ContractsJsonContext : JsonSerializerContext
{
}
