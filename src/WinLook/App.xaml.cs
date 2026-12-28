using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using WinLook.Services;

namespace WinLook;

public partial class App : Application
{
    private KeepAwakeService? _keepAwake;
    private StartupService? _startup;
    private SettingsService? _settings;
    private ShellExplorerService? _shellExplorer;
    private KeyboardHookService? _keyboardHook;
    private PreviewCoordinator? _coordinator;
    private TrayIconService? _trayIcon;
    private bool _exiting;

    public App()
    {
        InitializeComponent();
        UnhandledException += OnUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, e) => LogCrash("AppDomain", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            LogCrash("TaskScheduler", e.Exception);
            e.SetObserved();
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var dispatcher = DispatcherQueue.GetForCurrentThread();

        _keepAwake = new KeepAwakeService(dispatcher);
        _startup = new StartupService();
        _settings = new SettingsService();
        _shellExplorer = new ShellExplorerService();
        _keyboardHook = new KeyboardHookService(dispatcher);
        _coordinator = new PreviewCoordinator(dispatcher, _keyboardHook, _shellExplorer, _settings);

        _trayIcon = new TrayIconService(
            keepAwake: _keepAwake,
            startup: _startup,
            getQuickPreviewEnabled: () => _coordinator.IsEnabled,
            setQuickPreviewEnabled: enabled => _coordinator.IsEnabled = enabled,
            getAlwaysOnTop: () => _coordinator.AlwaysOnTop,
            setAlwaysOnTop: enabled => _coordinator.AlwaysOnTop = enabled,
            getCloseOnFocusLost: () => _coordinator.CloseOnFocusLost,
            setCloseOnFocusLost: enabled => _coordinator.CloseOnFocusLost = enabled,
            getAutoPlayMedia: () => _coordinator.AutoPlayMedia,
            setAutoPlayMedia: enabled => _coordinator.AutoPlayMedia = enabled,
            getAutoResizeToContent: () => _coordinator.AutoResizeToContent,
            setAutoResizeToContent: enabled => _coordinator.AutoResizeToContent = enabled,
            onExitRequested: RequestExit);

        _trayIcon.SystemAppearanceChanged += (_, _) => _coordinator?.NotifySystemAppearanceChanged();

        // Start in Windows 11 Efficiency Mode (EcoQoS) so idle & Keep Awake draw minimal CPU/battery.
        ResourceOptimizer.SetEfficiencyMode(true);
        _ = Task.Delay(1500).ContinueWith(_ => ResourceOptimizer.TrimMemoryToIdleBaseline(), TaskScheduler.Default);
    }

    private void RequestExit()
    {
        if (_exiting) return;
        _exiting = true;

        _trayIcon?.Dispose();
        _coordinator?.Dispose();
        _keyboardHook?.Dispose();
        _shellExplorer?.Dispose();
        _keepAwake?.Dispose();

        Exit();
    }

    private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        LogCrash("XamlUnhandled", e.Exception);
        // Keep tray utility resilient against malformed files or transient shell COM errors.
        e.Handled = true;
    }

    private static void LogCrash(string source, Exception? ex)
    {
        if (ex is null) return;
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinLook");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "crash.log");
            File.AppendAllText(path, $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}] {source}: {ex}\n\n");
        }
        catch
        {
            // Never throw from crash logger.
        }
    }
}
