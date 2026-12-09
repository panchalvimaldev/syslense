using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using SysLense.Agent.Collectors;

namespace SysLense.Agent.Windows;

/// <summary>
/// Adapter byte totals from <see cref="NetworkInterface.GetIPStatistics"/> (64-bit interface counters).
/// NDIS filter layers (QoS Packet Scheduler, WFP, Wi-Fi filter drivers …) are excluded: they are listed as
/// interfaces of their own and carry the same traffic as the adapter underneath, so summing them would count
/// every byte several times.
/// </summary>
internal sealed class WindowsNetworkSource : INetworkSource
{
    public IReadOnlyList<AdapterCounters> Read()
    {
        var filters = FilterInterfaceIds();
        var result = new List<AdapterCounters>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || filters.Contains(nic.Id))
            {
                continue;
            }

            try
            {
                var stats = nic.GetIPStatistics();
                result.Add(new AdapterCounters(nic.Id, nic.Name, nic.NetworkInterfaceType, stats.BytesReceived, stats.BytesSent));
            }
            catch (NetworkInformationException)
            {
                // Adapter vanished between enumeration and read; it will be picked up next time.
            }
        }

        return result;
    }

    /// <summary>Ids (as <see cref="NetworkInterface.Id"/>, "{GUID}") of interfaces flagged as NDIS filters.</summary>
    internal static HashSet<string> FilterInterfaceIds() => ReadInterfaceTable()
        .Where(r => r.IsFilter)
        .Select(r => r.Id)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    internal static List<(string Id, bool IsFilter)> ReadInterfaceTable()
    {
        var rows = new List<(string, bool)>();
        if (NativeMethods.GetIfTable2(out var table) != 0 || table == 0)
        {
            return rows; // Degrade: without the table, nothing is excluded.
        }

        try
        {
            var count = Marshal.ReadInt32(table);
            Span<byte> guid = stackalloc byte[16];
            for (var i = 0; i < count; i++)
            {
                var row = table + NativeMethods.MibIfTable2RowsOffset + (i * NativeMethods.MibIfRow2Size);
                for (var b = 0; b < 16; b++)
                {
                    guid[b] = Marshal.ReadByte(row, NativeMethods.MibIfRow2GuidOffset + b);
                }

                var flags = Marshal.ReadByte(row, NativeMethods.MibIfRow2FlagsOffset);
                rows.Add((new Guid(guid).ToString("B").ToUpperInvariant(), (flags & NativeMethods.IfFlagFilterInterface) != 0));
            }
        }
        finally
        {
            NativeMethods.FreeMibTable(table);
        }

        return rows;
    }
}
