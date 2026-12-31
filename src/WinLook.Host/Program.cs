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

        int exiting = 0;
        void RequestExit()
        {
            if (Interlocked.Exchange(ref exiting, 1) != 0) return;
            // Always post WM_QUIT on the Win32 message-loop thread; calling PostQuitMessage
            // from a ThreadPool thread (e.g., during auto-update) posts to the wrong queue
            // and leaves WinLook.exe alive while the installer tries to replace it.
            trayIcon.Dispatch(() => HostNativeMethods.PostQuitMessage(0));
        }

        var updateInstaller = new UpdateInstaller();
        using var updateService = new UpdateService(settings, updateInstaller, trayIcon.Dispatch, RequestExit);
        updateService.SetEnergySaverActive(energySaver.IsEnergySaverActive);

        energySaver.EnergySaverChanged += (_, isActive) =>
        {
            ResourceOptimizer.SetEnergySaverMode(isActive);
            supervisor.NotifyEnergySaverChanged(isActive);
            updateService.SetEnergySaverActive(isActive);
            if (isActive)
            {
                ResourceOptimizer.TrimMemoryToIdleBaseline();
            }
        };

        updateService.UpdateToastRequested += (_, toast) =>
            supervisor.SendShowUpdateToast(toast.Release, toast.Mode);
        updateService.OpenUpdateWindowRequested += (_, payload) =>
            supervisor.SendOpenUpdateWindow(payload);
        updateService.UpdatePayloadChanged += (_, payload) =>
            supervisor.SendUpdateStateChanged(payload);

        supervisor.UpdateCheckRequested += (_, _) =>
            _ = updateService.CheckForUpdatesAsync(isManual: true, openWindow: false);
        supervisor.StartDownloadRequested += (_, _) =>
            updateService.StartDownloadAndInstall();
        supervisor.CancelDownloadRequested += (_, _) =>
            updateService.CancelDownload();
        supervisor.SkipVersionRequested += (_, version) =>
            updateService.SkipVersion(version);
        supervisor.UpdateSettingsChanged += (_, updSettings) =>
            updateService.ApplySettings(updSettings);
        supervisor.ToastActionInvoked += (_, action) =>
        {
            if (string.Equals(action, "download", StringComparison.OrdinalIgnoreCase))
            {
                updateService.OpenUpdateWindow(focusSettings: false, triggerCheckIfIdle: false, autoStartDownload: true);
            }
            else
            {
                updateService.OpenUpdateWindow(focusSettings: false, triggerCheckIfIdle: false);
            }
        };
        supervisor.OpenUpdateWindowFromWorkerRequested += (_, _) =>
        {
            if (updateService.PendingUpdate is not null)
            {
                updateService.OpenUpdateWindow(focusSettings: false, triggerCheckIfIdle: false);
            }
            else
            {
                updateService.CheckForUpdatesManual();
            }
        };

        trayIcon.Attach(keepAwake, startup, settings, supervisor, updateService, RequestExit);
        supervisor.Start();
        updateService.Start();

        _ = Task.Delay(1500).ContinueWith(_ => ResourceOptimizer.TrimMemoryToIdleBaseline(), TaskScheduler.Default);

        while (HostNativeMethods.GetMessageW(out var msg, 0, 0, 0) > 0)
        {
            HostNativeMethods.TranslateMessage(msg);
            HostNativeMethods.DispatchMessageW(msg);
        }
    }
}
