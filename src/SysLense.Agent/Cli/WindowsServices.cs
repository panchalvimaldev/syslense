using System.ServiceProcess;

namespace SysLense.Agent.Cli;

/// <summary>Registers, starts, stops and removes the SysLense services through sc.exe. Needs elevation.</summary>
internal static class WindowsServices
{
    private static readonly TimeSpan s_stopTimeout = TimeSpan.FromSeconds(60);

    /// <summary>The service's state, or null when it is not installed.</summary>
    public static ServiceControllerStatus? State(ServiceDefinition service)
    {
        try
        {
            using var sc = new ServiceController(service.Name);
            return sc.Status;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Creates the service, or points an existing one at <paramref name="exe"/>, and starts it.</summary>
    public static void InstallAndStart(ServiceDefinition service, string exe, bool ownSid)
    {
        if (State(service) is null)
        {
            RunChecked(SystemCommands.CreateService(service, exe));
        }
        else
        {
            Stop(service);
            RunChecked(SystemCommands.ReconfigureService(service, exe));
        }

        RunChecked(SystemCommands.DescribeService(service));
        if (ownSid)
        {
            RunChecked(SystemCommands.ServiceSidUnrestricted(service));
        }

        RunChecked(SystemCommands.ServiceRecovery(service));
        RunChecked(SystemCommands.StartService(service));
    }

    /// <summary>Stops the service and waits for it. Throws when it does not stop in time.</summary>
    public static void Stop(ServiceDefinition service)
    {
        if (State(service) is null or ServiceControllerStatus.Stopped)
        {
            return;
        }

        // It may be stopping already, so only the state afterwards counts.
        ProcessRunner.Run(SystemCommands.StopService(service));
        using var sc = new ServiceController(service.Name);
        try
        {
            sc.WaitForStatus(ServiceControllerStatus.Stopped, s_stopTimeout);
        }
        catch (System.ServiceProcess.TimeoutException)
        {
            throw new InvalidOperationException($"The service {service.Name} did not stop within {s_stopTimeout.TotalSeconds:0} seconds. Stop it and try again.");
        }
    }

    /// <summary>Stops and removes the service. Returns false when it was not installed.</summary>
    public static bool Remove(ServiceDefinition service)
    {
        if (State(service) is null)
        {
            return false;
        }

        Stop(service);
        RunChecked(SystemCommands.DeleteService(service));
        return true;
    }

    /// <summary>True when the service is running now and still is after <paramref name="duration"/> (it did not fail at start).</summary>
    public static bool StaysRunning(ServiceDefinition service, TimeSpan duration)
    {
        try
        {
            using var sc = new ServiceController(service.Name);
            sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(60));
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ServiceProcess.TimeoutException)
        {
            return false;
        }

        Thread.Sleep(duration);
        return State(service) == ServiceControllerStatus.Running;
    }

    private static void RunChecked(SystemCommand command)
    {
        var (code, text) = ProcessRunner.Run(command);
        if (code != 0)
        {
            throw new InvalidOperationException($"'{command}' exited with {code}: {text}");
        }
    }
}
