namespace SysLense.Agent.Collection;

/// <summary>A raw reading of one process.</summary>
/// <param name="Pid">Process id.</param>
/// <param name="Name">Process name without extension.</param>
/// <param name="StartTimeUtc">Start time, null if not readable (used to detect pid reuse).</param>
/// <param name="TotalCpu">Total processor time, null if not readable.</param>
/// <param name="PrivateBytes">Private bytes.</param>
/// <param name="WorkingSetBytes">Working set.</param>
/// <param name="AppPool">IIS application pool name for w3wp, else null.</param>
internal sealed record ProcessReading(
    int Pid,
    string Name,
    DateTime? StartTimeUtc,
    TimeSpan? TotalCpu,
    long PrivateBytes,
    long WorkingSetBytes,
    string? AppPool);

/// <summary>A process reading with its CPU percentage over the last interval.</summary>
internal sealed record ProcessCpu(ProcessReading Reading, double? CpuPct);

/// <summary>Computes per-process CPU % between consecutive samples. Not thread-safe.</summary>
internal sealed class ProcessCpuTracker
{
    private Dictionary<(int Pid, DateTime? Start), TimeSpan> _previous = [];
    private DateTime? _previousSampleUtc;

    /// <summary>Seconds between the last two samples (0 after the first).</summary>
    public double LastIntervalSeconds { get; private set; }

    /// <summary>Records a sample and returns CPU % per process (null for processes not seen in the previous sample).</summary>
    public IReadOnlyList<ProcessCpu> Update(IReadOnlyList<ProcessReading> readings, DateTime nowUtc, int logicalProcessors)
    {
        var wall = _previousSampleUtc is { } prev ? nowUtc - prev : TimeSpan.Zero;
        LastIntervalSeconds = Math.Max(0, wall.TotalSeconds);

        var current = new Dictionary<(int, DateTime?), TimeSpan>(readings.Count);
        var result = new List<ProcessCpu>(readings.Count);
        foreach (var r in readings)
        {
            double? pct = null;
            if (r.TotalCpu is { } cpu)
            {
                var key = (r.Pid, r.StartTimeUtc);
                current[key] = cpu;
                if (_previous.TryGetValue(key, out var before) && cpu >= before)
                {
                    pct = CpuPercent(cpu - before, wall, logicalProcessors);
                }
            }

            result.Add(new ProcessCpu(r, pct));
        }

        _previous = current;
        _previousSampleUtc = nowUtc;
        return result;
    }

    /// <summary>CPU time over wall time across all logical processors, as a percentage clamped to [0, 100].</summary>
    internal static double? CpuPercent(TimeSpan cpuDelta, TimeSpan wall, int logicalProcessors)
    {
        if (wall <= TimeSpan.Zero || logicalProcessors <= 0)
        {
            return null;
        }

        var pct = cpuDelta.TotalSeconds / (wall.TotalSeconds * logicalProcessors) * 100.0;
        return Math.Clamp(pct, 0, 100);
    }
}
