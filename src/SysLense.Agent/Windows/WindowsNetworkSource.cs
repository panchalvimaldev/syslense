using System.Net.NetworkInformation;
using SysLense.Agent.Collectors;

namespace SysLense.Agent.Windows;

/// <summary>Adapter byte totals from <see cref="NetworkInterface.GetIPStatistics"/> (64-bit interface counters).</summary>
internal sealed class WindowsNetworkSource : INetworkSource
{
    public IReadOnlyList<AdapterCounters> Read()
    {
        var result = new List<AdapterCounters>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up)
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
}
