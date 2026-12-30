using WinLook.Host.Interop;
using WinLook.Host.Services;
using WinLook.Logging;
using WinLook.Services;

namespace WinLook.Host;

internal static class Program
{
    private const string SingleInstanceMutexName = @"Local\WinLook_SingleInstance_Mutex_v1";

    [STAThread]
    private static void Main(string[] args)
    {
        using var instanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            return;
        }

        AppDomain.CurrentDomain.UnhandledException += (_, e) => CrashLogger.Log("Host.AppDomain", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            CrashLogger.Log("Host.TaskScheduler", e.Exception);
            e.SetObserved();
        };

        // Run the Host permanently in Windows 11 Efficiency Mode (EcoQoS) for minimal CPU/battery.
        ResourceOptimizer.SetEfficiencyMode(true);

        using var trayIcon = new TrayIconService();
        using var energySaver = new EnergySaverMonitor(trayIcon.Dispatch);
        energySaver.Start(initialWaitMs: 150);
        ResourceOptimizer.SetEnergySaverMode(energySaver.IsEnergySaverActive);

        using var keepAwake = new KeepAwakeService(trayIcon.Dispatch);
        var settings = new SettingsService();
        var startup = new StartupService();
        using var supervisor = new WorkerSupervisor(settings, trayIcon.Dispatch);
        supervisor.NotifyEnergySaverChanged(energySaver.IsEnergySaverActive);

        energySaver.EnergySaverChanged += (_, isActive) =>
        {
            ResourceOptimizer.SetEnergySaverMode(isActive);
            supervisor.NotifyEnergySaverChanged(isActive);
            if (isActive)
            {
                ResourceOptimizer.TrimMemoryToIdleBaseline();
            }
        };

        bool exiting = false;
        void RequestExit()
        {
            if (exiting) return;
            exiting = true;
            HostNativeMethods.PostQuitMessage(0);
        }

        trayIcon.Attach(keepAwake, startup, settings, supervisor, RequestExit);
        supervisor.Start();

        _ = Task.Delay(1500).ContinueWith(_ => ResourceOptimizer.TrimMemoryToIdleBaseline(), TaskScheduler.Default);

        while (HostNativeMethods.GetMessageW(out var msg, 0, 0, 0) > 0)
        {
            HostNativeMethods.TranslateMessage(msg);
            HostNativeMethods.DispatchMessageW(msg);
        }
    }
}
