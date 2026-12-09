using System.Runtime.InteropServices;
using System.Security.Principal;

namespace SysLense.Agent.Windows;

/// <summary>A registered task as Task Scheduler reports it.</summary>
/// <param name="Path">Full path, e.g. <c>\Backups\Upload</c>.</param>
/// <param name="Xml">The task definition XML.</param>
/// <param name="State">TASK_STATE: 0 Unknown, 1 Disabled, 2 Queued, 3 Ready, 4 Running.</param>
/// <param name="LastResult">Last run result; <c>0x41303</c> when it never ran.</param>
internal sealed record RawScheduledTask(
    string Path,
    string? Xml,
    int State,
    bool Enabled,
    DateTime? LastRunUtc,
    int? LastResult,
    DateTime? NextRunUtc,
    int MissedRuns);

/// <summary>Enumerates scheduled tasks (read-only).</summary>
internal interface IScheduledTaskSource
{
    /// <summary>Tasks outside the excluded folders, and problems (folders that could not be read).</summary>
    (IReadOnlyList<RawScheduledTask> Tasks, IReadOnlyList<string> Problems) Read(IReadOnlyCollection<string> excludedFolders);

    /// <summary>Account name of a SID, or null if it cannot be resolved.</summary>
    string? ResolveAccount(string sid);
}

/// <summary>
/// Reads Task Scheduler 2.0 through its COM API. Only enumeration and property getters are declared and called:
/// the slots of methods that change tasks are placeholders, so the agent cannot run, enable or delete a task.
/// </summary>
internal sealed class TaskSchedulerSource : IScheduledTaskSource
{
    private const int EnumHidden = 1;

    public (IReadOnlyList<RawScheduledTask> Tasks, IReadOnlyList<string> Problems) Read(IReadOnlyCollection<string> excludedFolders)
    {
        var tasks = new List<RawScheduledTask>();
        var problems = new List<string>();
        var service = (ITaskService)new TaskSchedulerClass();
        try
        {
            service.Connect(null, null, null, null);
            var root = service.GetFolder("\\");
            try
            {
                Walk(root, excludedFolders, tasks, problems);
            }
            finally
            {
                Marshal.ReleaseComObject(root);
            }
        }
        finally
        {
            Marshal.FinalReleaseComObject(service);
        }

        return (tasks, problems);
    }

    public string? ResolveAccount(string sid)
    {
        try
        {
            return new SecurityIdentifier(sid).Translate(typeof(NTAccount)).Value;
        }
        catch (Exception ex) when (ex is ArgumentException or IdentityNotMappedException or SystemException)
        {
            return null;
        }
    }

    private static void Walk(ITaskFolder folder, IReadOnlyCollection<string> excluded, List<RawScheduledTask> tasks, List<string> problems)
    {
        string path = "\\";
        try
        {
            path = folder.Path;
            var collection = folder.GetTasks(EnumHidden);
            try
            {
                for (var i = 1; i <= collection.Count; i++)
                {
                    var task = collection[i];
                    try
                    {
                        tasks.Add(ToRaw(task));
                    }
                    catch (COMException ex)
                    {
                        problems.Add($"Task in {path}: {ex.Message}");
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(task);
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(collection);
            }

            var folders = folder.GetFolders(0);
            try
            {
                for (var i = 1; i <= folders.Count; i++)
                {
                    var sub = folders[i];
                    try
                    {
                        if (!IsExcluded(sub.Path, excluded))
                        {
                            Walk(sub, excluded, tasks, problems);
                        }
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(sub);
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(folders);
            }
        }
        catch (UnauthorizedAccessException)
        {
            problems.Add($"Access denied to task folder {path}.");
        }
        catch (COMException ex)
        {
            problems.Add($"Task folder {path}: {ex.Message}");
        }
    }

    /// <summary>True if <paramref name="path"/> is one of <paramref name="excluded"/> or inside one.</summary>
    internal static bool IsExcluded(string path, IReadOnlyCollection<string> excluded) =>
        excluded.Any(e => path.Equals(e, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(e.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));

    private static RawScheduledTask ToRaw(IRegisteredTask task)
    {
        string? xml;
        try
        {
            xml = task.Xml;
        }
        catch (COMException)
        {
            xml = null; // e.g. a task whose definition is corrupt.
        }

        var lastResult = task.LastTaskResult;
        return new RawScheduledTask(task.Path, xml, task.State, task.Enabled, FromOleDate(task.LastRunTime), lastResult,
            FromOleDate(task.NextRunTime), task.NumberOfMissedRuns);
    }

    /// <summary>Task Scheduler reports local times; "never" is 1899-12-30 or 1999-11-30.</summary>
    internal static DateTime? FromOleDate(double value)
    {
        if (value <= 0)
        {
            return null;
        }

        var local = DateTime.FromOADate(value);
        return local.Year < 2000 ? null : DateTime.SpecifyKind(local, DateTimeKind.Local).ToUniversalTime();
    }

    [ComImport]
    [Guid("0F87369F-A4E5-4CFC-BD3E-73E6154572DD")]
    private class TaskSchedulerClass
    {
    }

    [ComImport]
    [Guid("2FABA4C7-4DA9-4013-9697-20CC3FD40F85")]
    [InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface ITaskService
    {
        ITaskFolder GetFolder([MarshalAs(UnmanagedType.BStr)] string path);

        void ReservedGetRunningTasks();

        void ReservedNewTask();

        void Connect([MarshalAs(UnmanagedType.Struct)] object? serverName, [MarshalAs(UnmanagedType.Struct)] object? user,
            [MarshalAs(UnmanagedType.Struct)] object? domain, [MarshalAs(UnmanagedType.Struct)] object? password);
    }

    [ComImport]
    [Guid("8CFAC062-A080-4C15-9A88-AA7C2AF80DFC")]
    [InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface ITaskFolder
    {
        string Name { [return: MarshalAs(UnmanagedType.BStr)] get; }

        string Path { [return: MarshalAs(UnmanagedType.BStr)] get; }

        void ReservedGetFolder();

        ITaskFolderCollection GetFolders(int flags);

        void ReservedCreateFolder();

        void ReservedDeleteFolder();

        void ReservedGetTask();

        IRegisteredTaskCollection GetTasks(int flags);
    }

    [ComImport]
    [Guid("79184A66-8664-423F-97F1-637356A5D812")]
    [InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface ITaskFolderCollection
    {
        int Count { get; }

        ITaskFolder this[[MarshalAs(UnmanagedType.Struct)] object index] { get; }
    }

    [ComImport]
    [Guid("86627EB4-42A7-41E4-A4D9-AC33A72F2D52")]
    [InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IRegisteredTaskCollection
    {
        int Count { get; }

        IRegisteredTask this[[MarshalAs(UnmanagedType.Struct)] object index] { get; }
    }

    [ComImport]
    [Guid("9C86F320-DEE3-4DD1-B972-A303F26B061E")]
    [InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IRegisteredTask
    {
        string Name { [return: MarshalAs(UnmanagedType.BStr)] get; }

        string Path { [return: MarshalAs(UnmanagedType.BStr)] get; }

        int State { get; }

        bool Enabled { [return: MarshalAs(UnmanagedType.VariantBool)] get; }

        void ReservedPutEnabled();

        void ReservedRun();

        void ReservedRunEx();

        void ReservedGetInstances();

        double LastRunTime { get; }

        int LastTaskResult { get; }

        int NumberOfMissedRuns { get; }

        double NextRunTime { get; }

        void ReservedGetDefinition();

        string Xml { [return: MarshalAs(UnmanagedType.BStr)] get; }
    }
}
