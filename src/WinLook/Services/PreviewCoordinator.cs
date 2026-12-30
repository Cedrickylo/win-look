using Microsoft.UI.Dispatching;
using WinLook.Ipc;
using WinLook.Views;

namespace WinLook.Services;

/// <summary>
/// Coordinates Spacebar triggers, debounced arrow-key scrubbing (~50ms),
/// COM session lifecycle, and PreviewWindow open/hot-swap/close transitions.
/// </summary>
public sealed class PreviewCoordinator : IDisposable
{
    private const int ArrowDebounceMs = 50;
    private const int ArrowDebounceEnergySaverMs = 110;

    private readonly DispatcherQueue _dispatcherQueue;
    private readonly KeyboardHookService _keyboardHook;
    private readonly ShellExplorerService _shellExplorer;
    private readonly SettingsService _settings;
    private PreviewWindow? _previewWindow;

    private CancellationTokenSource? _debounceCts;
    private string? _pendingPath;
    private bool _alwaysOnTop;
    private bool _closeOnFocusLost;
    private bool _autoPlayMedia;
    private bool _autoResizeToContent;
    private bool _isEnergySaverActive;
    private bool _disposed;

    public event EventHandler<bool>? AlwaysOnTopChanged;

    public bool AlwaysOnTop
    {
        get => _alwaysOnTop;
        set
        {
            if (_alwaysOnTop == value) return;
            _alwaysOnTop = value;
            _settings.SetAlwaysOnTop(value);
            _previewWindow?.SetAlwaysOnTop(value);
        }
    }

    public bool CloseOnFocusLost
    {
        get => _closeOnFocusLost;
        set
        {
            if (_closeOnFocusLost == value) return;
            _closeOnFocusLost = value;
            _settings.SetCloseOnFocusLost(value);
            _previewWindow?.SetCloseOnFocusLost(value);
        }
    }

    public bool AutoPlayMedia
    {
        get => _autoPlayMedia;
        set
        {
            if (_autoPlayMedia == value) return;
            _autoPlayMedia = value;
            _settings.SetAutoPlayMedia(value);
            _previewWindow?.SetAutoPlayMedia(value);
        }
    }

    public bool AutoResizeToContent
    {
        get => _autoResizeToContent;
        set
        {
            if (_autoResizeToContent == value) return;
            _autoResizeToContent = value;
            _settings.SetAutoResizeToContent(value);
            _previewWindow?.SetAutoResizeToContent(value);
        }
    }

    public void ApplySettings(QuickLookSettings settings)
    {
        _alwaysOnTop = settings.AlwaysOnTop;
        _closeOnFocusLost = settings.CloseOnFocusLost;
        _autoPlayMedia = settings.AutoPlayMedia;
        _autoResizeToContent = settings.AutoResizeToContent;

        _previewWindow?.SetAlwaysOnTop(settings.AlwaysOnTop);
        _previewWindow?.SetCloseOnFocusLost(settings.CloseOnFocusLost);
        _previewWindow?.SetAutoPlayMedia(settings.AutoPlayMedia);
        _previewWindow?.SetAutoResizeToContent(settings.AutoResizeToContent);
    }

    public void NotifySystemAppearanceChanged()
    {
        _previewWindow?.RefreshSystemAppearance();
    }

    public void SetEnergySaverActive(bool isActive)
    {
        if (_isEnergySaverActive == isActive) return;
        _isEnergySaverActive = isActive;
        _previewWindow?.SetEnergySaverActive(isActive);
    }

    public bool IsEnabled
    {
        get => _keyboardHook.IsEnabled;
        set
        {
            _keyboardHook.IsEnabled = value;
            if (!value && _previewWindow is { IsPreviewVisible: true })
            {
                _previewWindow.ClosePreview();
            }
        }
    }

    public void SuspendPreview()
    {
        CancelDebounce();
        _pendingPath = null;
        _keyboardHook.IsEnabled = false;
        if (_previewWindow is { IsPreviewVisible: true })
        {
            _previewWindow.ClosePreview();
        }
        _shellExplorer.ReleaseSession();
    }

    public void ResumePreview()
    {
        _keyboardHook.IsEnabled = true;
    }

    public PreviewCoordinator(
        DispatcherQueue dispatcherQueue,
        KeyboardHookService keyboardHook,
        ShellExplorerService shellExplorer,
        SettingsService settings,
        bool initialEnergySaverActive = false)
    {
        _dispatcherQueue = dispatcherQueue;
        _keyboardHook = keyboardHook;
        _shellExplorer = shellExplorer;
        _settings = settings;
        _alwaysOnTop = _settings.GetAlwaysOnTop();
        _closeOnFocusLost = _settings.GetCloseOnFocusLost();
        _autoPlayMedia = _settings.GetAutoPlayMedia();
        _autoResizeToContent = _settings.GetAutoResizeToContent();
        _isEnergySaverActive = initialEnergySaverActive;

        _keyboardHook.IsPreviewOpenProvider = () => _previewWindow is { IsPreviewVisible: true };
        _keyboardHook.PreviewWindowHwndProvider = () => _previewWindow?.Hwnd ?? 0;
        _keyboardHook.ShellPreviewHostHwndProvider = () => _previewWindow?.ShellPreviewHostHwnd ?? 0;
        _keyboardHook.ActiveExplorerHwndProvider = () => _shellExplorer.ActiveExplorerHwnd;

        _keyboardHook.SpaceTriggerRequested += OnSpaceTriggerRequested;
        _keyboardHook.CloseRequested += OnCloseRequested;
        _keyboardHook.ArrowNavigationRequested += OnArrowNavigationRequested;
    }

    private void OnSpaceTriggerRequested(object? sender, nint fgHwnd)
    {
        if (_disposed) return;

        if (!_shellExplorer.TryAcquireSelection(fgHwnd, out string? selectedPath) || string.IsNullOrWhiteSpace(selectedPath))
        {
            return;
        }

        // Boost out of EcoQoS while opening/decoding for snappy Spacebar response.
        ResourceOptimizer.SetEfficiencyMode(false);
        EnsureWindowCreated();
        _pendingPath = selectedPath;
        _previewWindow!.OpenForFile(selectedPath, fgHwnd);
    }

    private void OnCloseRequested(object? sender, EventArgs e)
    {
        if (_disposed) return;
        CancelDebounce();
        _previewWindow?.ClosePreview();
    }

    private void OnArrowNavigationRequested(object? sender, int vkCode)
    {
        if (_disposed || _previewWindow is not { IsPreviewVisible: true }) return;

        string? nextPath = _previewWindow.RunWithFocusLostSuppressed(() => _shellExplorer.NavigateAndGetSelection(vkCode));
        if (string.IsNullOrWhiteSpace(nextPath)) return;

        if (string.Equals(nextPath, _pendingPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _pendingPath = nextPath;

        CancelDebounce();
        var cts = new CancellationTokenSource();
        _debounceCts = cts;
        _ = DebouncedHotSwapAsync(nextPath, cts.Token);
    }

    private async Task DebouncedHotSwapAsync(string filePath, CancellationToken ct)
    {
        try
        {
            await Task.Delay(_isEnergySaverActive ? ArrowDebounceEnergySaverMs : ArrowDebounceMs, ct);
            if (!ct.IsCancellationRequested && !_disposed && _previewWindow is { IsPreviewVisible: true })
            {
                _previewWindow.HotSwapFile(filePath);
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer arrow keypress or close.
        }
    }

    private void EnsureWindowCreated()
    {
        if (_previewWindow is not null) return;

        _previewWindow = new PreviewWindow(_alwaysOnTop, _closeOnFocusLost, _autoPlayMedia, _autoResizeToContent, _isEnergySaverActive);
        _previewWindow.PreviewClosed += OnPreviewWindowClosed;
        _previewWindow.AlwaysOnTopChanged += OnPreviewAlwaysOnTopChanged;
    }

    private void OnPreviewAlwaysOnTopChanged(object? sender, bool alwaysOnTop)
    {
        _alwaysOnTop = alwaysOnTop;
        _settings.SetAlwaysOnTop(alwaysOnTop);
        AlwaysOnTopChanged?.Invoke(this, alwaysOnTop);
    }

    private void OnPreviewWindowClosed(object? sender, EventArgs e)
    {
        CancelDebounce();
        _pendingPath = null;
        _shellExplorer.ReleaseSession();
        // Return to Windows 11 Efficiency Mode (EcoQoS) while idle.
        ResourceOptimizer.SetEfficiencyMode(true);
    }

    private void CancelDebounce()
    {
        if (_debounceCts is not null)
        {
            _debounceCts.Cancel();
            _debounceCts.Dispose();
            _debounceCts = null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        CancelDebounce();
        _keyboardHook.SpaceTriggerRequested -= OnSpaceTriggerRequested;
        _keyboardHook.CloseRequested -= OnCloseRequested;
        _keyboardHook.ArrowNavigationRequested -= OnArrowNavigationRequested;

        if (_previewWindow is not null)
        {
            _previewWindow.PreviewClosed -= OnPreviewWindowClosed;
            _previewWindow.AlwaysOnTopChanged -= OnPreviewAlwaysOnTopChanged;
            _previewWindow.ForceDestroy();
            _previewWindow = null;
        }

        _shellExplorer.ReleaseSession();
    }
}
