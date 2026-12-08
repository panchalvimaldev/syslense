using System.Reflection;
using Microsoft.Win32;
using SysLense.Agent.Collectors;
using SysLense.Contracts.Payloads;

namespace SysLense.Agent.Windows;

/// <summary>Hardware and OS facts from the registry and Win32.</summary>
internal sealed class WindowsHostInfoSource : IHostInfoSource
{
    public static string AgentVersion { get; } =
        typeof(WindowsHostInfoSource).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            .Split('+')[0]
        ?? "0.0.0";

    public int LogicalProcessors => Environment.ProcessorCount;

    public HostSnapshotPayload Read(DateTime nowUtc)
    {
        using var cv = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        using var cpu = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");

        var build = int.TryParse(cv?.GetValue("CurrentBuild") as string, out var b) ? b : Environment.OSVersion.Version.Build;
        var ubr = cv?.GetValue("UBR") is int u ? u : (int?)null;
        var display = (cv?.GetValue("DisplayVersion") ?? cv?.GetValue("ReleaseId")) as string;
        var uptime = TimeSpan.FromMilliseconds(Environment.TickCount64);
        var tz = TimeZoneInfo.Local;

        return new HostSnapshotPayload(
            TimestampUtc: nowUtc,
            MachineName: Environment.MachineName,
            OsProductName: (cv?.GetValue("ProductName") as string)?.Trim() ?? "Windows",
            OsVersion: Environment.OSVersion.Version.ToString(),
            OsBuild: build,
            OsUpdateRevision: ubr,
            OsDisplayVersion: display,
            CpuModel: (cpu?.GetValue("ProcessorNameString") as string)?.Trim() ?? "unknown",
            LogicalProcessors: Environment.ProcessorCount,
            TotalPhysicalMemoryBytes: TotalPhysicalMemory(),
            LastBootUtc: nowUtc - uptime,
            UptimeSeconds: (long)uptime.TotalSeconds,
            TimeZoneId: tz.Id,
            TimeZoneUtcOffsetMinutes: (int)tz.GetUtcOffset(nowUtc).TotalMinutes,
            AgentVersion: AgentVersion);
    }

    internal static long TotalPhysicalMemory()
    {
        var status = new NativeMethods.MemoryStatusEx { Length = 64 };
        return NativeMethods.GlobalMemoryStatusEx(ref status) ? (long)status.TotalPhys : GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
    }
}
