using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SysLense.Agent.Windows;

/// <summary>PDH query handle; closes the query on release.</summary>
internal sealed class SafePdhQueryHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public SafePdhQueryHandle()
        : base(ownsHandle: true)
    {
    }

    protected override bool ReleaseHandle() => NativeMethods.PdhCloseQuery(handle) == 0;
}

internal static partial class NativeMethods
{
    // ---- PDH -------------------------------------------------------------------------------------------
    internal const uint PdhMoreData = 0x800007D2;
    internal const uint PdhInvalidData = 0xC0000BC6;
    internal const uint PdhNoData = 0x800007D5;
    internal const uint PdhCalcNegativeDenominator = 0x800007D6;
    internal const uint PdhCalcNegativeValue = 0x800007D8;
    internal const uint PdhCstatusValidData = 0;
    internal const uint PdhCstatusNewData = 1;
    internal const uint PdhFmtDouble = 0x00000200;
    internal const uint PdhFmtNoCap100 = 0x00008000;

    /// <summary>sizeof(PDH_FMT_COUNTERVALUE_ITEM_W): name pointer, then an 8-byte aligned {DWORD status; union value}.</summary>
    internal const int PdhItemSize = 24;
    internal const int PdhItemStatusOffset = 8;
    internal const int PdhItemValueOffset = 16;

    [LibraryImport("pdh.dll", EntryPoint = "PdhOpenQueryW", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial uint PdhOpenQuery(string? dataSource, nint userData, out SafePdhQueryHandle query);

    [LibraryImport("pdh.dll", EntryPoint = "PdhAddEnglishCounterW", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial uint PdhAddEnglishCounter(SafePdhQueryHandle query, string fullCounterPath, nint userData,
        out nint counter);

    [LibraryImport("pdh.dll")]
    internal static partial uint PdhCollectQueryData(SafePdhQueryHandle query);

    [LibraryImport("pdh.dll", EntryPoint = "PdhGetFormattedCounterArrayW")]
    internal static partial uint PdhGetFormattedCounterArray(nint counter, uint format, ref uint bufferSize,
        out uint itemCount, nint itemBuffer);

    [LibraryImport("pdh.dll")]
    internal static partial uint PdhCloseQuery(nint query);

    // ---- Memory ----------------------------------------------------------------------------------------
    [StructLayout(LayoutKind.Sequential)]
    internal struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    // ---- Process command line --------------------------------------------------------------------------
    internal const uint ProcessQueryLimitedInformation = 0x1000;
    internal const int ProcessCommandLineInformation = 60;
    internal const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial SafeProcessHandle OpenProcess(uint desiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

    [LibraryImport("ntdll.dll")]
    internal static partial int NtQueryInformationProcess(SafeProcessHandle processHandle, int processInformationClass,
        nint processInformation, int processInformationLength, out int returnLength);

    // ---- IP Helper ---------------------------------------------------------------------------------------
    // MIB_IF_TABLE2 is { ULONG NumEntries; MIB_IF_ROW2 Table[]; } with the rows 8-byte aligned.
    internal const int MibIfTable2RowsOffset = 8;

    /// <summary>sizeof(MIB_IF_ROW2).</summary>
    internal const int MibIfRow2Size = 1352;

    /// <summary>MIB_IF_ROW2.InterfaceGuid (after the 8-byte LUID and 4-byte index).</summary>
    internal const int MibIfRow2GuidOffset = 12;

    /// <summary>MIB_IF_ROW2.InterfaceAndOperStatusFlags: a BOOLEAN bit field after AccessType/DirectionType.</summary>
    internal const int MibIfRow2FlagsOffset = 1152;

    /// <summary>FilterInterface bit: an NDIS filter layer (e.g. "Wi-Fi-QoS Packet Scheduler-0000") stacked on an adapter.</summary>
    internal const byte IfFlagFilterInterface = 0x02;

    [LibraryImport("iphlpapi.dll")]
    internal static partial uint GetIfTable2(out nint table);

    [LibraryImport("iphlpapi.dll")]
    internal static partial void FreeMibTable(nint memory);
}
