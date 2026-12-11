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
[JsonSerializable(typeof(IisRequestsPayload))]
[JsonSerializable(typeof(IisClientsPayload))]
[JsonSerializable(typeof(IisSamplesPayload))]
[JsonSerializable(typeof(IisSitesPayload))]
[JsonSerializable(typeof(SqlStatusPayload))]
[JsonSerializable(typeof(SqlWaitsPayload))]
[JsonSerializable(typeof(SqlRequestsPayload))]
[JsonSerializable(typeof(SqlMemoryPayload))]
[JsonSerializable(typeof(SqlQueriesPayload))]
[JsonSerializable(typeof(SqlConfigPayload))]
[JsonSerializable(typeof(SqlJobsPayload))]
[JsonSerializable(typeof(SqlJobHistoryPayload))]
[JsonSerializable(typeof(SqlBackupsPayload))]
[JsonSerializable(typeof(SqlErrorLogPayload))]
[JsonSerializable(typeof(SqlCommandLogPayload))]
[JsonSerializable(typeof(SqlIndexesPayload))]
[JsonSerializable(typeof(SqlFragmentationPayload))]
[JsonSerializable(typeof(WindowsEventsPayload))]
[JsonSerializable(typeof(AppLogEntriesPayload))]
[JsonSerializable(typeof(AppLogMinutesPayload))]
[JsonSerializable(typeof(AppLogSourcesPayload))]
[JsonSerializable(typeof(ScheduledTasksPayload))]
[JsonSerializable(typeof(ScheduledTaskRunsPayload))]
[JsonSerializable(typeof(BatchPage))]
[JsonSerializable(typeof(AgentHealth))]
public sealed partial class ContractsJsonContext : JsonSerializerContext
{
}
