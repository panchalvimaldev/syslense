using System.Globalization;
using System.Runtime.InteropServices;
using SysLense.Agent.Collection;
using SysLense.Agent.Collectors;

namespace SysLense.Agent.Windows;

/// <summary>
/// Reads counters through PDH using <c>PdhAddEnglishCounter</c>, so English counter paths work on any Windows
/// display language. Counters that cannot be added are reported in <see cref="Unavailable"/> instead of failing.
/// </summary>
internal sealed class PdhCounterSource : ICounterSource
{
    private readonly SafePdhQueryHandle _query;
    private readonly List<(string Path, nint Handle)> _counters = [];
    private readonly Dictionary<string, string> _unavailable = new(StringComparer.OrdinalIgnoreCase);

    public PdhCounterSource(IEnumerable<string> englishPaths)
    {
        var status = NativeMethods.PdhOpenQuery(null, 0, out _query);
        if (status != 0)
        {
            _query.Dispose();
            throw new InvalidOperationException(Describe("PdhOpenQuery failed", status));
        }

        foreach (var path in englishPaths)
        {
            status = NativeMethods.PdhAddEnglishCounter(_query, path, 0, out var counter);
            if (status == 0)
            {
                _counters.Add((path, counter));
            }
            else
            {
                _unavailable[path] = Describe("not available", status);
            }
        }

        if (_counters.Count == 0)
        {
            _query.Dispose();
            throw new InvalidOperationException("No performance counters could be added: " +
                string.Join("; ", _unavailable.Select(kv => kv.Key + " " + kv.Value)));
        }
    }

    public IReadOnlyDictionary<string, string> Unavailable => _unavailable;

    public IReadOnlyList<CounterReading> Collect()
    {
        var status = NativeMethods.PdhCollectQueryData(_query);
        if (status != 0 && status != NativeMethods.PdhNoData)
        {
            throw new InvalidOperationException(Describe("PdhCollectQueryData failed", status));
        }

        var readings = new List<CounterReading>(64);
        foreach (var (path, handle) in _counters)
        {
            ReadArray(path, handle, readings);
        }

        return readings;
    }

    public void Dispose() => _query.Dispose();

    private static void ReadArray(string path, nint counter, List<CounterReading> into)
    {
        const uint format = NativeMethods.PdhFmtDouble | NativeMethods.PdhFmtNoCap100;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            uint size = 0;
            var status = NativeMethods.PdhGetFormattedCounterArray(counter, format, ref size, out _, 0);
            if (status != NativeMethods.PdhMoreData)
            {
                // First sample of a rate counter (PDH_INVALID_DATA) or no instances: nothing to read yet.
                return;
            }

            var buffer = Marshal.AllocHGlobal((nint)size);
            try
            {
                status = NativeMethods.PdhGetFormattedCounterArray(counter, format, ref size, out var count, buffer);
                if (status == NativeMethods.PdhMoreData)
                {
                    continue; // Instances appeared between calls; retry with the new size.
                }

                if (status != 0)
                {
                    return;
                }

                for (var i = 0; i < count; i++)
                {
                    var item = buffer + (i * NativeMethods.PdhItemSize);
                    var cstatus = (uint)Marshal.ReadInt32(item, NativeMethods.PdhItemStatusOffset);
                    if (cstatus is not (NativeMethods.PdhCstatusValidData or NativeMethods.PdhCstatusNewData))
                    {
                        continue;
                    }

                    var name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(item)) ?? string.Empty;
                    var value = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item, NativeMethods.PdhItemValueOffset));
                    into.Add(new CounterReading(path, name, value));
                }

                return;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }

    private static string Describe(string what, uint status) =>
        string.Create(CultureInfo.InvariantCulture, $"{what} (PDH 0x{status:X8})");
}

internal sealed class PdhCounterSourceFactory : ICounterSourceFactory
{
    public ICounterSource Create(IReadOnlyList<CounterSpec> specs) => new PdhCounterSource(specs.Select(s => s.Path));
}
