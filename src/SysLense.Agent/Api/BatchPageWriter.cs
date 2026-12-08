using System.IO.Pipelines;
using System.Text.Json;
using SysLense.Agent.Storage;

namespace SysLense.Agent.Api;

/// <summary>
/// Streams a <see cref="Contracts.Api.BatchPage"/> as JSON, embedding stored payloads verbatim (no re-parsing),
/// using the same camelCase shape as <see cref="Contracts.ContractsJsonContext"/>.
/// </summary>
internal static class BatchPageWriter
{
    public static async Task WriteAsync(PipeWriter output, long since, StoredBatchPage page, CancellationToken cancellationToken)
    {
        await using var writer = new Utf8JsonWriter(output);
        writer.WriteStartObject();
        writer.WriteStartArray("items");
        foreach (var item in page.Items)
        {
            writer.WriteStartObject();
            writer.WriteNumber("cursor", item.Cursor);
            writer.WriteString("kind", item.Kind);
            writer.WriteString("createdUtc", item.CreatedUtc);
            writer.WritePropertyName("payload");
            writer.WriteRawValue(item.PayloadJson, skipInputValidation: true);
            writer.WriteEndObject();

            if (writer.BytesPending > 64 * 1024)
            {
                await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        writer.WriteEndArray();
        writer.WriteNumber("nextCursor", page.Items.Count > 0 ? page.Items[^1].Cursor : since);
        writer.WriteBoolean("hasMore", page.HasMore);
        writer.WriteNumber("oldestAvailableCursor", page.OldestAvailableCursor);
        writer.WriteNumber("latestCursor", page.LatestCursor);
        writer.WriteEndObject();
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}
