using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Windows.System.Power;
using WinLook.Ipc;
using WinLook.Logging;
using WinLook.Services;

namespace WinLook;

public partial class App : Application
{
    private DispatcherQueue? _dispatcher;
    private SettingsService? _settings;
    private ShellExplorerService? _shellExplorer;
    private KeyboardHookService? _keyboardHook;
    private EnergySaverMonitor? _energySaverMonitor;
    private PreviewCoordinator? _coordinator;
    private HostIpcClient? _ipcClient;
    private bool _exiting;

    public App()
    {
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
        _shellExplorer = new ShellExplorerService();
        _keyboardHook = new KeyboardHookService(_dispatcher);
        _coordinator = new PreviewCoordinator(_dispatcher, _keyboardHook, _shellExplorer, _settings, initialEnergySaver);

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
                _coordinator?.ResumePreview();
                _ = _ipcClient?.SendAsync(new WorkerToHostMessage(WorkerEventType.Resumed));
            });

        _ipcClient.AppearanceChanged += (_, _) =>
            _dispatcher.TryEnqueue(() => _coordinator?.NotifySystemAppearanceChanged());

        _ipcClient.EnergySaverChanged += (_, hostActive) =>
            _dispatcher.TryEnqueue(() => ApplyEnergySaverState(hostActive || (_energySaverMonitor?.IsEnergySaverActive ?? false)));

        _ipcClient.ShutdownRequested += (_, _) =>
            _dispatcher.TryEnqueue(RequestExit);

        _coordinator.AlwaysOnTopChanged += (_, alwaysOnTop) =>
            _ = _ipcClient?.SendAsync(new WorkerToHostMessage(WorkerEventType.AlwaysOnTopChanged, alwaysOnTop));

        _ipcClient.Start();

        // Start in Windows 11 Efficiency Mode (EcoQoS) so idle worker draws minimal CPU/battery.
        ResourceOptimizer.SetEfficiencyMode(true);
        _ = Task.Delay(1500).ContinueWith(_ => ResourceOptimizer.TrimMemoryToIdleBaseline(), TaskScheduler.Default);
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
