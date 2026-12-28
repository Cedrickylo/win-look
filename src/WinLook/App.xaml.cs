using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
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

        _settings = new SettingsService();
        _shellExplorer = new ShellExplorerService();
        _keyboardHook = new KeyboardHookService(_dispatcher);
        _coordinator = new PreviewCoordinator(_dispatcher, _keyboardHook, _shellExplorer, _settings);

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

        _ipcClient.ShutdownRequested += (_, _) =>
            _dispatcher.TryEnqueue(RequestExit);

        _coordinator.AlwaysOnTopChanged += (_, alwaysOnTop) =>
            _ = _ipcClient?.SendAsync(new WorkerToHostMessage(WorkerEventType.AlwaysOnTopChanged, alwaysOnTop));

        _ipcClient.Start();

        // Start in Windows 11 Efficiency Mode (EcoQoS) so idle worker draws minimal CPU/battery.
        ResourceOptimizer.SetEfficiencyMode(true);
        _ = Task.Delay(1500).ContinueWith(_ => ResourceOptimizer.TrimMemoryToIdleBaseline(), TaskScheduler.Default);
    }

    private void RequestExit()
    {
        if (_exiting) return;
        _exiting = true;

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
