using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Windows.System.Power;
using WinLook.Ipc;
using WinLook.Logging;
using WinLook.Models;
using WinLook.Services;
using WinLook.Views;

namespace WinLook;

public partial class App : Application
{
    private readonly bool _initialUiOnly;
    private DispatcherQueue? _dispatcher;
    private SettingsService? _settings;
    private ShellExplorerService? _shellExplorer;
    private KeyboardHookService? _keyboardHook;
    private EnergySaverMonitor? _energySaverMonitor;
    private PreviewCoordinator? _coordinator;
    private UpdateNotificationService? _updateNotifications;
    private UpdateWindow? _updateWindow;
    private AboutWindow? _aboutWindow;
    private HostIpcClient? _ipcClient;
    private bool _exiting;

    public App(bool uiOnly = false)
    {
        _initialUiOnly = uiOnly;
        InitializeComponent();
        UnhandledException += OnUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, e) => CrashLogger.Log("Preview.AppDomain", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            CrashLogger.Log("Preview.TaskScheduler", e.Exception);
            e.SetObserved();
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _dispatcher = DispatcherQueue.GetForCurrentThread();

        // Start Energy Saver monitoring before any window is created, waiting briefly (~150ms)
        // for the initial GUID_ENERGY_SAVER_STATUS callback so startup immediately reflects live state.
        _energySaverMonitor = new EnergySaverMonitor(action => _dispatcher.TryEnqueue(() => action()));
        _energySaverMonitor.Start(initialWaitMs: 150);
        try
        {
            _energySaverMonitor.SetWinRtEnergySaverOn(PowerManager.EnergySaverStatus == EnergySaverStatus.On);
            PowerManager.EnergySaverStatusChanged += OnWinRtEnergySaverStatusChanged;
        }
        catch
        {
            // Ignore on environments where WinRT PowerManager is unavailable.
        }

        bool initialEnergySaver = _energySaverMonitor.IsEnergySaverActive;
        ResourceOptimizer.SetEnergySaverMode(initialEnergySaver);

        _settings = new SettingsService();

        if (!_initialUiOnly)
        {
            EnsurePreviewPipelineInitialized(initialEnergySaver);
        }

        _updateNotifications = new UpdateNotificationService();
        _updateNotifications.Initialize();
        _updateNotifications.ActionInvoked += (_, action) =>
            _ = _ipcClient?.SendAsync(new WorkerToHostMessage(WorkerEventType.ToastActionInvoked, StringValue: action));

        _energySaverMonitor.EnergySaverChanged += (_, isActive) => ApplyEnergySaverState(isActive);

        _ipcClient = new HostIpcClient();
        _ipcClient.SettingsReceived += (_, settings) =>
            _dispatcher.TryEnqueue(() => _coordinator?.ApplySettings(settings));

        _ipcClient.SuspendRequested += (_, _) =>
            _dispatcher.TryEnqueue(() =>
            {
                _coordinator?.SuspendPreview();
                ResourceOptimizer.SetEfficiencyMode(true);
                ResourceOptimizer.TrimMemoryToIdleBaseline();
                _ = _ipcClient?.SendAsync(new WorkerToHostMessage(WorkerEventType.Suspended));
            });

        _ipcClient.ResumeRequested += (_, _) =>
            _dispatcher.TryEnqueue(() =>
            {
                EnsurePreviewPipelineInitialized(_energySaverMonitor?.IsEnergySaverActive ?? false);
                _coordinator?.ResumePreview();
                _ = _ipcClient?.SendAsync(new WorkerToHostMessage(WorkerEventType.Resumed));
            });

        _ipcClient.AppearanceChanged += (_, _) =>
            _dispatcher.TryEnqueue(() =>
            {
                _coordinator?.NotifySystemAppearanceChanged();
                _updateWindow?.RefreshSystemAppearance();
                _aboutWindow?.RefreshSystemAppearance();
            });

        _ipcClient.EnergySaverChanged += (_, hostActive) =>
            _dispatcher.TryEnqueue(() => ApplyEnergySaverState(hostActive || (_energySaverMonitor?.IsEnergySaverActive ?? false)));

        _ipcClient.ShowUpdateToastReceived += (_, toast) =>
            _dispatcher.TryEnqueue(() =>
            {
                if (toast.Payload.Release is not null)
                {
                    _updateNotifications?.ShowUpdateAvailable(toast.Payload.Release, toast.Mode);
                }
            });

        _ipcClient.OpenUpdateWindowReceived += (_, payload) =>
            _dispatcher.TryEnqueue(() => ShowOrUpdateUpdateWindow(payload, bringToFront: true));

        _ipcClient.UpdateStateChangedReceived += (_, payload) =>
            _dispatcher.TryEnqueue(() =>
            {
                _updateWindow?.ApplyPayload(payload, bringToFront: false);
            });

        _ipcClient.OpenAboutWindowReceived += (_, payload) =>
            _dispatcher.TryEnqueue(() => ShowOrUpdateAboutWindow(payload));

        _ipcClient.ShutdownRequested += (_, _) =>
            _dispatcher.TryEnqueue(RequestExit);

        _ipcClient.Start();

        // Start in Windows 11 Efficiency Mode (EcoQoS) so idle worker draws minimal CPU/battery.
        ResourceOptimizer.SetEfficiencyMode(true);
        _ = Task.Delay(1500).ContinueWith(_ => ResourceOptimizer.TrimMemoryToIdleBaseline(), TaskScheduler.Default);
    }

    private void EnsurePreviewPipelineInitialized(bool initialEnergySaver)
    {
        if (_coordinator is not null || _dispatcher is null || _settings is null) return;

        _shellExplorer = new ShellExplorerService();
        _keyboardHook = new KeyboardHookService(_dispatcher);
        _coordinator = new PreviewCoordinator(_dispatcher, _keyboardHook, _shellExplorer, _settings, initialEnergySaver);
        _coordinator.AlwaysOnTopChanged += (_, alwaysOnTop) =>
            _ = _ipcClient?.SendAsync(new WorkerToHostMessage(WorkerEventType.AlwaysOnTopChanged, alwaysOnTop));
    }

    private void ShowOrUpdateUpdateWindow(UpdateWindowPayload payload, bool bringToFront)
    {
        if (_exiting) return;

        try
        {
            if (bringToFront)
            {
                ResourceOptimizer.SetEfficiencyMode(false);
            }

            if (_updateWindow is null)
            {
                var win = new UpdateWindow(_energySaverMonitor?.IsEnergySaverActive ?? false);
                win.CheckRequested += (_, _) =>
                    _ = _ipcClient?.SendAsync(new WorkerToHostMessage(WorkerEventType.RequestUpdateCheck));
                win.StartDownloadRequested += (_, _) =>
                    _ = _ipcClient?.SendAsync(new WorkerToHostMessage(WorkerEventType.RequestStartDownload));
                win.CancelDownloadRequested += (_, _) =>
                    _ = _ipcClient?.SendAsync(new WorkerToHostMessage(WorkerEventType.RequestCancelDownload));
                win.SkipVersionRequested += (_, version) =>
                    _ = _ipcClient?.SendAsync(new WorkerToHostMessage(WorkerEventType.RequestSkipVersion, StringValue: version));
                win.SettingsChanged += (_, updSettings) =>
                    _ = _ipcClient?.SendAsync(new WorkerToHostMessage(WorkerEventType.UpdateSettingsChanged, UpdateSettings: updSettings));
                win.WindowDismissed += (_, _) =>
                {
                    _ = _ipcClient?.SendAsync(new WorkerToHostMessage(WorkerEventType.UpdateWindowClosed));
                    ResourceOptimizer.SetEfficiencyMode(true);
                    ResourceOptimizer.TrimMemoryToIdleBaseline();
                };
                _updateWindow = win;
            }

            _updateWindow.ApplyPayload(payload, bringToFront);
        }
        catch (Exception ex)
        {
            CrashLogger.Log("Preview.ShowOrUpdateUpdateWindow", ex);
            try { _updateWindow?.ForceDestroy(); } catch { }
            _updateWindow = null;
        }
    }

    private void ShowOrUpdateAboutWindow(AboutWindowPayload payload)
    {
        if (_exiting) return;

        try
        {
            ResourceOptimizer.SetEfficiencyMode(false);

            if (_aboutWindow is null)
            {
                var win = new AboutWindow(_energySaverMonitor?.IsEnergySaverActive ?? false);
                win.OpenUpdatesRequested += (_, _) =>
                    _ = _ipcClient?.SendAsync(new WorkerToHostMessage(WorkerEventType.RequestOpenUpdateWindow));
                win.WindowDismissed += (_, _) =>
                {
                    _ = _ipcClient?.SendAsync(new WorkerToHostMessage(WorkerEventType.AboutWindowClosed));
                    ResourceOptimizer.SetEfficiencyMode(true);
                    ResourceOptimizer.TrimMemoryToIdleBaseline();
                };
                _aboutWindow = win;
            }

            _aboutWindow.ShowPayload(payload);
        }
        catch (Exception ex)
        {
            CrashLogger.Log("Preview.ShowOrUpdateAboutWindow", ex);
            try { _aboutWindow?.ForceDestroy(); } catch { }
            _aboutWindow = null;
        }
    }

    private void OnWinRtEnergySaverStatusChanged(object? sender, object e)
    {
        try
        {
            _energySaverMonitor?.SetWinRtEnergySaverOn(PowerManager.EnergySaverStatus == EnergySaverStatus.On);
        }
        catch
        {
            // Ignore transient WinRT errors.
        }
    }

    private void ApplyEnergySaverState(bool isActive)
    {
        ResourceOptimizer.SetEnergySaverMode(isActive);
        _coordinator?.SetEnergySaverActive(isActive);
        _updateWindow?.SetEnergySaverActive(isActive);
        _aboutWindow?.SetEnergySaverActive(isActive);
    }

    private void RequestExit()
    {
        if (_exiting) return;
        _exiting = true;

        try
        {
            PowerManager.EnergySaverStatusChanged -= OnWinRtEnergySaverStatusChanged;
        }
        catch
        {
            // Ignore on exit.
        }

        try { _updateWindow?.ForceDestroy(); } catch { }
        _updateWindow = null;
        try { _aboutWindow?.ForceDestroy(); } catch { }
        _aboutWindow = null;
        _updateNotifications?.Dispose();
        _energySaverMonitor?.Dispose();
        _ipcClient?.Dispose();
        _coordinator?.Dispose();
        _keyboardHook?.Dispose();
        _shellExplorer?.Dispose();

        Exit();
    }

    private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        CrashLogger.Log("Preview.XamlUnhandled", e.Exception);
        // Keep Quick Preview resilient against malformed files or transient shell COM errors.
        e.Handled = true;
    }
}
