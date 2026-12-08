using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using SysLense.Agent.Collection;
using SysLense.Agent.Collectors;

namespace SysLense.Agent.Windows;

/// <summary>Reads processes via <see cref="Process.GetProcesses()"/>; protected processes simply lack CPU/start time.</summary>
internal sealed class WindowsProcessSource : IProcessSource
{
    public IReadOnlyList<ProcessReading> Read()
    {
        var processes = Process.GetProcesses();
        var result = new List<ProcessReading>(processes.Length);
        foreach (var p in processes)
        {
            using (p)
            {
                try
                {
                    var name = p.ProcessName;
                    DateTime? start = null;
                    TimeSpan? cpu = null;
                    try
                    {
                        start = p.StartTime.ToUniversalTime();
                        cpu = p.TotalProcessorTime;
                    }
                    catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
                    {
                        // Access denied for protected/system processes: keep memory figures only.
                    }

                    var appPool = string.Equals(name, "w3wp", StringComparison.OrdinalIgnoreCase)
                        ? AppPoolName.FromCommandLine(ProcessCommandLine.TryGet(p.Id))
                        : null;

                    result.Add(new ProcessReading(p.Id, name, start, cpu, p.PrivateMemorySize64, p.WorkingSet64, appPool));
                }
                catch (InvalidOperationException)
                {
                    // Process exited during enumeration.
                }
            }
        }

        return result;
    }
}

/// <summary>Reads another process's command line (Windows 8.1+/Server 2012 R2+) with minimal access rights.</summary>
internal static class ProcessCommandLine
{
    public static string? TryGet(int pid)
    {
        using var handle = NativeMethods.OpenProcess(NativeMethods.ProcessQueryLimitedInformation, false, pid);
        if (handle.IsInvalid)
        {
            return null;
        }

        var status = NativeMethods.NtQueryInformationProcess(handle, NativeMethods.ProcessCommandLineInformation, 0, 0,
            out var needed);
        if (status != NativeMethods.StatusInfoLengthMismatch || needed <= 0 || needed > 1 << 20)
        {
            return null;
        }

        var buffer = Marshal.AllocHGlobal(needed);
        try
        {
            status = NativeMethods.NtQueryInformationProcess(handle, NativeMethods.ProcessCommandLineInformation, buffer,
                needed, out _);
            if (status != 0)
            {
                return null;
            }

            // UNICODE_STRING { USHORT Length; USHORT MaximumLength; PWSTR Buffer; } — Buffer is pointer-aligned.
            var lengthBytes = (ushort)Marshal.ReadInt16(buffer);
            var text = Marshal.ReadIntPtr(buffer, IntPtr.Size);
            return text == 0 ? null : Marshal.PtrToStringUni(text, lengthBytes / 2);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}
