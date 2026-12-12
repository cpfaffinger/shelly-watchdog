using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using System.ServiceProcess;

namespace ShellyWatchdog.Gui;

public enum ServiceRunState
{
    NotInstalled,
    Stopped,
    Starting,
    Running,
    Stopping,
    Other
}

/// <summary>Starts and stops the Windows service. Querying works for every user, changing needs elevation.</summary>
public static class ServiceManager
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public static ServiceRunState Query()
    {
        try
        {
            using var sc = new ServiceController(ControlProtocol.ServiceName);
            return sc.Status switch
            {
                ServiceControllerStatus.Running => ServiceRunState.Running,
                ServiceControllerStatus.Stopped => ServiceRunState.Stopped,
                ServiceControllerStatus.StartPending => ServiceRunState.Starting,
                ServiceControllerStatus.StopPending => ServiceRunState.Stopping,
                _ => ServiceRunState.Other
            };
        }
        catch (InvalidOperationException)
        {
            return ServiceRunState.NotInstalled;
        }
    }

    public static Task StartAsync() => Task.Run(() => Run(sc =>
    {
        if (sc.Status == ServiceControllerStatus.Running) return;
        sc.Start();
        sc.WaitForStatus(ServiceControllerStatus.Running, Timeout);
    }));

    public static Task StopAsync() => Task.Run(() => Run(sc =>
    {
        if (sc.Status == ServiceControllerStatus.Stopped) return;
        sc.Stop();
        sc.WaitForStatus(ServiceControllerStatus.Stopped, Timeout);
    }));

    private static void Run(Action<ServiceController> action)
    {
        try
        {
            using var sc = new ServiceController(ControlProtocol.ServiceName);
            action(sc);
        }
        catch (InvalidOperationException ex) when (ex.InnerException is Win32Exception win32)
        {
            // The outer message only says "cannot open service"; the reason is inside
            throw new InvalidOperationException(win32.Message, ex);
        }
        catch (System.ServiceProcess.TimeoutException)
        {
            throw new InvalidOperationException("The service did not react within 30 seconds.");
        }
    }
}

public static class Elevation
{
    public static bool IsElevated { get; } = Check();

    private static bool Check()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    /// <summary>Starts a second, elevated instance (UAC prompt). Returns false if the user declined.</summary>
    public static bool RestartElevated()
    {
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" });
            return true;
        }
        catch (Win32Exception)
        {
            return false;
        }
    }
}
