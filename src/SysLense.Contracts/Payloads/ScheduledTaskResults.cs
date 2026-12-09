namespace SysLense.Contracts.Payloads;

/// <summary>Task Scheduler states and results.</summary>
public static class ScheduledTaskResults
{
    /// <summary>SCHED_S_TASK_RUNNING.</summary>
    public const int Running = 0x41301;

    /// <summary>SCHED_S_TASK_HAS_NOT_RUN.</summary>
    public const int HasNotRun = 0x41303;

    /// <summary>SCHED_S_TASK_QUEUED.</summary>
    public const int Queued = 0x41325;

    /// <summary>Name of a TASK_STATE value.</summary>
    public static string State(int state) => state switch
    {
        1 => "Disabled",
        2 => "Queued",
        3 => "Ready",
        4 => "Running",
        _ => "Unknown",
    };

    /// <summary>Readable result; null for "has not run yet".</summary>
    public static string? Describe(int? result) => result switch
    {
        null or HasNotRun => null,
        0 => "Success",
        Running => "Running",
        0x41302 => "Task disabled",
        0x41304 => "No more runs scheduled",
        0x41306 => "Terminated by a user or the time limit",
        Queued => "Queued",
        unchecked((int)0x8004130F) => "Failed: credentials for the run-as account are not stored",
        unchecked((int)0x8004131F) => "Not started: an instance is already running",
        unchecked((int)0x800710E0) => "Refused: the operator or administrator refused the request",
        unchecked((int)0x80070002) => "Failed: file not found",
        unchecked((int)0x80070005) => "Failed: access denied",
        unchecked((int)0x80041326) => "Failed: the task is disabled",
        unchecked((int)0xC000013A) => "Terminated: the application was closed (Ctrl+C)",
        { } r when r is > -65536 and < 65536 => $"Exit code {r}",
        { } r => $"Error 0x{r:X8}",
    };

    /// <summary>True if the last result means the run failed (not running, not "never ran").</summary>
    public static bool IsFailure(int? result) => result is { } r && r is not (0 or Running or HasNotRun or Queued or 0x41302 or 0x41304);
}
