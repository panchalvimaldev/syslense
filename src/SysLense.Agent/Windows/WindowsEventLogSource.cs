using System.Diagnostics.Eventing.Reader;
using SysLense.Agent.Events;

namespace SysLense.Agent.Windows;

/// <summary>Reads event log channels. Throws <see cref="EventLogNotFoundException"/> for a missing channel.</summary>
internal interface IEventLogSource
{
    /// <summary>Record id of the newest event in the channel (0 if empty).</summary>
    long LatestRecordId(string channel);

    /// <summary>Up to <paramref name="max"/> events matching <paramref name="xpath"/>, oldest first.</summary>
    IReadOnlyList<RawEvent> Read(string channel, string xpath, int max);
}

/// <summary>Reads Windows event logs with <see cref="EventLogReader"/> (read-only).</summary>
internal sealed class WindowsEventLogSource : IEventLogSource
{
    public long LatestRecordId(string channel)
    {
        using var reader = new EventLogReader(new EventLogQuery(channel, PathType.LogName) { ReverseDirection = true });
        using var newest = reader.ReadEvent();
        return newest?.RecordId ?? 0;
    }

    public IReadOnlyList<RawEvent> Read(string channel, string xpath, int max)
    {
        var list = new List<RawEvent>();
        using var reader = new EventLogReader(new EventLogQuery(channel, PathType.LogName, xpath)) { BatchSize = 256 };
        while (list.Count < max)
        {
            using var record = reader.ReadEvent();
            if (record is null)
            {
                break;
            }

            list.Add(new RawEvent(
                channel,
                record.RecordId ?? 0,
                (record.TimeCreated ?? DateTime.UtcNow).ToUniversalTime(),
                record.ProviderName ?? "(unknown)",
                record.Id,
                record.Level,
                Properties(record),
                Message(record)));
        }

        return list;
    }

    private static List<string?> Properties(EventRecord record)
    {
        try
        {
            return record.Properties.Select(p => p.Value?.ToString()).ToList();
        }
        catch (EventLogException)
        {
            return [];
        }
    }

    /// <summary>The rendered message; null when the provider's message file is missing or cannot be loaded.</summary>
    private static string? Message(EventRecord record)
    {
        try
        {
            return record.FormatDescription();
        }
        catch (Exception ex) when (ex is EventLogException or InvalidOperationException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
