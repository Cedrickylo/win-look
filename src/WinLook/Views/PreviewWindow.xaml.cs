using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Win32;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.System;
using Windows.UI;
using Windows.UI.ViewManagement;
using WinLook.Interop;
using WinLook.Models;
using WinLook.Previewers;
using WinLook.Services;
using WinRT.Interop;

namespace WinLook.Views;

public sealed partial class PreviewWindow : Window
{
    private const int DefaultWindowWidth = 920;
    private const int DefaultWindowHeight = 640;

    private readonly UISettings _uiSettings = new();
    private readonly AccessibilitySettings _accessibilitySettings = new();
    private readonly nint _hwnd;
    private readonly AppWindow _appWindow;
    private readonly OverlappedPresenter _presenter;
    private readonly Visual _rootVisual;
    private readonly Compositor _compositor;
    private readonly NativeMethods.WinEventDelegate _foregroundChangedDelegate;

    private nint _foregroundWinEventHook;
    private PdfPreviewSession? _pdfSession;
    private ShellPreviewHandlerHost? _shellPreviewHost;
    private MediaPlayer? _activeMediaPlayer;
    private MediaPlayerElement? _activeMediaElement;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _auxCts;
    private CancellationTokenSource? _idleTrimCts;

    private string? _currentFilePath;
    private FileDetailsInfo? _currentDetails;
    private IReadOnlyList<PptSlideInfo>? _currentSlides;
    private int _currentSlideIndex;
    private IReadOnlyList<WordPageInfo>? _currentWordPages;
    private int _currentWordPageIndex;
    private IReadOnlyList<SpreadsheetSheetData>? _currentSheets;
    private int _currentSheetIndex;
    private SpreadsheetSheetData? _activeSpreadsheetSheet;
    private double _currentDpiScale = 1.0;
    private bool _xamlRootHooked;
    private bool _isVisible;
    private bool _isPendingReveal;
    private nint _pendingAnchorHwnd;
    private bool _isPinned;
    private bool _closeOnFocusLost;
    private bool _autoPlayMedia;
    private bool _autoResizeToContent;
    private bool _suppressFocusLostClose;
    private long _suppressFocusLostUntilTick;
    private nint _castFlyoutActiveHwnd;
    private bool _isDraggingWindow;
    private NativeMethods.POINT _dragStartCursor;
    private PointInt32 _dragStartWindowPos;
    private bool _isDarkTheme;
    private bool _isEnergySaverActive;
    private bool _backdropTransitionInitialized;
    private bool _backdropTargetTransparency;
    private int _backdropTransitionVersion;
    private Storyboard? _backdropStoryboard;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _backdropAttachDelayTimer;
    private ElementTheme? _docCanvasThemeOverride;
    private bool _isClosing;
    private bool _allowRealClose;

    public nint Hwnd => _hwnd;
    public nint ShellPreviewHostHwnd => _shellPreviewHost?.HostHwnd ?? 0;
    public bool IsPreviewVisible => _isVisible;
    public bool IsPinned => _isPinned;

    public event EventHandler? PreviewClosed;
    public event EventHandler<bool>? AlwaysOnTopChanged;

    public PreviewWindow(
        bool initialAlwaysOnTop = false,
        bool initialCloseOnFocusLost = false,
        bool initialAutoPlayMedia = true,
        bool initialAutoResizeToContent = true,
        bool initialEnergySaverActive = false)
    {
        InitializeComponent();

        _hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(_hwnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);
        _presenter = (OverlappedPresenter)_appWindow.Presenter;

        _rootVisual = ElementCompositionPreview.GetElementVisual(RootGrid);
        _compositor = _rootVisual.Compositor;
        _foregroundChangedDelegate = OnSystemForegroundChanged;
        _isEnergySaverActive = initialEnergySaverActive;

        ConfigureExplorerWindowChrome();
        ApplyAppIcon();
        ApplySystemVisualSettings();
        SetAlwaysOnTop(initialAlwaysOnTop, raiseEvent: false);
        _closeOnFocusLost = initialCloseOnFocusLost;
        _autoPlayMedia = initialAutoPlayMedia;
        _autoResizeToContent = initialAutoResizeToContent;

        _uiSettings.ColorValuesChanged += OnUiSettingsChanged;
        _uiSettings.AdvancedEffectsEnabledChanged += OnUiSettingsChanged;

        _appWindow.Closing += OnAppWindowClosing;
        _appWindow.Changed += OnAppWindowChanged;
        Activated += OnWindowActivated;

        // Keep window hidden at startup until triggered by Spacebar.
        RootGrid.Loaded += OnRootGridLoaded;
        _appWindow.Resize(new SizeInt32(DefaultWindowWidth, DefaultWindowHeight));
        _appWindow.Hide();
    }

    private void OnRootGridLoaded(object sender, RoutedEventArgs e)
    {
        if (_xamlRootHooked || RootGrid.XamlRoot is null) return;
        _xamlRootHooked = true;
        _currentDpiScale = RootGrid.XamlRoot.RasterizationScale;
        RootGrid.XamlRoot.Changed += OnXamlRootChanged;
    }

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        double newScale = sender.RasterizationScale;
        if (newScale <= 0 || Math.Abs(newScale - _currentDpiScale) < 0.001)
        {
            return;
        }

        double ratio = newScale / Math.Max(0.5, _currentDpiScale);
        _currentDpiScale = newScale;

        if (_isVisible)
        {
            // Scale window proportionally to the new device DPI scale, clamped to the current monitor's work area.
            nint hMon = NativeMethods.MonitorFromWindow(_hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
            var mi = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
            if (NativeMethods.GetMonitorInfoW(hMon, ref mi))
            {
                var work = mi.rcWork;
                int minW = (int)Math.Round(640 * newScale);
                int minH = (int)Math.Round(460 * newScale);
                int maxW = Math.Max(minW, (int)(work.Width * 0.92));
                int maxH = Math.Max(minH, (int)(work.Height * 0.90));

                int scaledW = Math.Clamp((int)Math.Round(_appWindow.Size.Width * ratio), minW, maxW);
                int scaledH = Math.Clamp((int)Math.Round(_appWindow.Size.Height * ratio), minH, maxH);

                int x = Math.Clamp(_appWindow.Position.X, work.Left, Math.Max(work.Left, work.Right - scaledW));
                int y = Math.Clamp(_appWindow.Position.Y, work.Top, Math.Max(work.Top, work.Bottom - scaledH));
                _appWindow.MoveAndResize(new RectInt32(x, y, scaledW, scaledH));
            }

            if (_shellPreviewHost is { IsActive: true })
            {
                _shellPreviewHost.UpdateBounds(GetViewportScreenRect(), _isPinned);
            }
        }
    }

    private double GetEffectiveDpiScale(nint hMonitor = 0)
    {
        if (hMonitor != 0
            && NativeMethods.GetDpiForMonitor(hMonitor, NativeMethods.MDT_EFFECTIVE_DPI, out uint monDpiX, out _) == 0
            && monDpiX >= 96)
        {
            return monDpiX / 96.0;
        }

        if (RootGrid.XamlRoot is { RasterizationScale: > 0 } root)
        {
            return root.RasterizationScale;
        }

        uint winDpi = NativeMethods.GetDpiForWindow(_hwnd);
        return winDpi >= 96 ? winDpi / 96.0 : 1.0;
    }

    public void SetCloseOnFocusLost(bool enabled)
    {
        _closeOnFocusLost = enabled;
        if (!enabled)
        {
            _castFlyoutActiveHwnd = 0;
        }
        UpdateForegroundWinEventHook();
    }

    public void SetAutoPlayMedia(bool enabled)
    {
        _autoPlayMedia = enabled;
    }

    public void SetAutoResizeToContent(bool enabled)
    {
        _autoResizeToContent = enabled;
    }

    private void UpdateForegroundWinEventHook()
    {
        bool shouldHook = _isVisible && _closeOnFocusLost && !_isClosing;
        if (shouldHook && _foregroundWinEventHook == 0)
        {
            _foregroundWinEventHook = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_SYSTEM_FOREGROUND,
                NativeMethods.EVENT_SYSTEM_FOREGROUND,
                0,
                _foregroundChangedDelegate,
                0,
                0,
                NativeMethods.WINEVENT_OUTOFCONTEXT);
        }
        else if (!shouldHook && _foregroundWinEventHook != 0)
        {
            NativeMethods.UnhookWinEvent(_foregroundWinEventHook);
            _foregroundWinEventHook = 0;
        }
    }

    private bool IsFocusLostSuppressed() =>
        _suppressFocusLostClose || Environment.TickCount64 < _suppressFocusLostUntilTick;

    public T RunWithFocusLostSuppressed<T>(Func<T> action)
    {
        bool wasForeground = NativeMethods.GetForegroundWindow() == _hwnd;
        _suppressFocusLostUntilTick = Environment.TickCount64 + 300;
        bool prevSuppress = _suppressFocusLostClose;
        _suppressFocusLostClose = true;
        try
        {
            T result = action();
            if (wasForeground && _isVisible && !_isClosing && NativeMethods.GetForegroundWindow() != _hwnd)
            {
                NativeMethods.SetForegroundWindow(_hwnd);
            }
            return result;
        }
        finally
        {
            _suppressFocusLostClose = prevSuppress;
            _suppressFocusLostUntilTick = Environment.TickCount64 + 200;
        }
    }

    private bool CanCloseOnFocusLost() =>
        _closeOnFocusLost && _isVisible && !_isClosing && !IsFocusLostSuppressed();

    private void OnSystemForegroundChanged(
        nint hWinEventHook,
        uint eventType,
        nint hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (!CanCloseOnFocusLost())
        {
            return;
        }

        if (IsWindowPartOfPreview(hwnd))
        {
            return;
        }

        ClosePreview();
    }

    private bool IsWindowPartOfPreview(nint hwnd)
    {
        if (hwnd == 0) return true;
        if (hwnd == _hwnd || NativeMethods.IsChild(_hwnd, hwnd)) return true;

        if (NativeMethods.GetWindow(hwnd, NativeMethods.GW_OWNER) == _hwnd)
        {
            return true;
        }

        if (_shellPreviewHost is { IsActive: true } && _shellPreviewHost.ContainsWindow(hwnd))
        {
            return true;
        }

        NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == (uint)Environment.ProcessId)
        {
            return true;
        }

        // Ignore transient foreground hops to the Windows taskbar, system tray, overflow popup,
        // or Alt+Tab / Task View overlays so they do not spuriously dismiss the preview.
        if (IsTaskbarOrTrayWindow(hwnd) || IsShellTaskSwitcherWindow(hwnd))
        {
            return true;
        }

        // Ignore Windows Cast / device picker flyouts spawned by clicking inside the media player.
        if (_activeMediaElement is not null)
        {
            if (hwnd == _castFlyoutActiveHwnd && _castFlyoutActiveHwnd != 0)
            {
                return true;
            }

            if (IsCursorInsidePreviewWindow() && IsCastFlyoutCandidate(hwnd, pid))
            {
                _castFlyoutActiveHwnd = hwnd;
                return true;
            }
        }

        _castFlyoutActiveHwnd = 0;
        return false;
    }

    private bool IsCursorInsidePreviewWindow()
    {
        if (!NativeMethods.GetCursorPos(out var pt) || !NativeMethods.GetWindowRect(_hwnd, out var rect))
        {
            return false;
        }

        return pt.X >= rect.Left && pt.X <= rect.Right && pt.Y >= rect.Top && pt.Y <= rect.Bottom;
    }

    private static bool IsTaskbarOrTrayWindow(nint hwnd)
    {
        string className = NativeMethods.GetWindowClassName(hwnd);
        return className.Equals("Shell_TrayWnd", StringComparison.Ordinal)
            || className.Equals("Shell_SecondaryTrayWnd", StringComparison.Ordinal)
            || className.Equals("NotifyIconOverflowWindow", StringComparison.Ordinal)
            || className.Equals("TopLevelWindowForOverflowXamlIsland", StringComparison.Ordinal);
    }

    private static bool IsShellTaskSwitcherWindow(nint hwnd)
    {
        string className = NativeMethods.GetWindowClassName(hwnd);
        return className.Equals("MultitaskingViewFrame", StringComparison.Ordinal)
            || className.Equals("ForegroundStaging", StringComparison.Ordinal)
            || className.Equals("XamlExplorerHostIslandWindow", StringComparison.Ordinal);
    }

    private static bool IsCastFlyoutCandidate(nint hwnd, uint pid)
    {
        string className = NativeMethods.GetWindowClassName(hwnd);
        if (className.Contains("Cast", StringComparison.OrdinalIgnoreCase)
            || className.Contains("DevicePicker", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string title = NativeMethods.GetWindowText(hwnd);
        if (title.Contains("Cast", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string imagePath = NativeMethods.GetProcessImageName(pid);
        if (string.IsNullOrEmpty(imagePath)) return false;

        string exeName = Path.GetFileName(imagePath);
        return exeName.Equals("CastToDevice.exe", StringComparison.OrdinalIgnoreCase)
            || exeName.Equals("WMPDMVUI.exe", StringComparison.OrdinalIgnoreCase)
            || exeName.Equals("PickerHost.exe", StringComparison.OrdinalIgnoreCase)
            || exeName.Equals("ShellExperienceHost.exe", StringComparison.OrdinalIgnoreCase)
            || exeName.Equals("ShellHost.exe", StringComparison.OrdinalIgnoreCase);
    }

    private void ApplyAppIcon()
    {
        try
        {
            string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "WinLook.ico");
            if (File.Exists(iconPath))
            {
                _appWindow.SetIcon(iconPath);
            }
        }
        catch
        {
            // Ignore if icon asset is unavailable.
        }
    }

    public void SetAlwaysOnTop(bool enabled, bool raiseEvent = true)
    {
        _isPinned = enabled;
        _presenter.IsAlwaysOnTop = enabled;
        PinButton.IsChecked = enabled;
        PinButtonIcon.Glyph = enabled ? "\uE840" : "\uE718";
        ToolTipService.SetToolTip(PinButton, enabled ? "Always on top (On)" : "Keep preview always on top");

        NativeMethods.SetWindowPos(
            _hwnd,
            enabled ? NativeMethods.HWND_TOPMOST : NativeMethods.HWND_NOTOPMOST,
            0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);

        if (_isVisible)
        {
            VirtualDesktopPinService.SetPinnedOnAllDesktops(_hwnd, enabled);
        }

        _shellPreviewHost?.SetTopMost(enabled);

        if (raiseEvent)
        {
            AlwaysOnTopChanged?.Invoke(this, enabled);
        }
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (_shellPreviewHost is { IsActive: true } && (args.DidPositionChange || args.DidSizeChange))
        {
            _shellPreviewHost.UpdateBounds(GetViewportScreenRect(), _isPinned);
        }
    }

    private unsafe void ConfigureExplorerWindowChrome()
    {
        ExtendsContentIntoTitleBar = true;
        _appWindow.TitleBar.ExtendsContentIntoTitleBar = true;

        _presenter.IsMinimizable = false;
        _presenter.IsMaximizable = false;
        _presenter.IsResizable = true;
        _presenter.SetBorderAndTitleBar(hasBorder: true, hasTitleBar: false);

        // Native Windows 11 rounded corners + system 1px border stroke.
        int cornerPref = NativeMethods.DWMWCP_ROUND;
        NativeMethods.DwmSetWindowAttribute(_hwnd, NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE, &cornerPref, sizeof(int));

        uint defaultBorder = NativeMethods.DWMWA_COLOR_DEFAULT;
        NativeMethods.DwmSetWindowAttribute(_hwnd, NativeMethods.DWMWA_BORDER_COLOR, &defaultBorder, sizeof(uint));
    }

    public void RefreshSystemAppearance()
    {
        DispatcherQueue.TryEnqueue(ApplySystemVisualSettings);
    }

    public void SetEnergySaverActive(bool isActive)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isEnergySaverActive == isActive) return;
            _isEnergySaverActive = isActive;
            ApplySystemVisualSettings();

            if (isActive && !_isVisible)
            {
                ResourceOptimizer.TrimMemoryToIdleBaseline();
            }
        });
    }

    private void OnUiSettingsChanged(UISettings sender, object args)
    {
        DispatcherQueue.TryEnqueue(ApplySystemVisualSettings);
    }

    private bool IsHighContrastEnabled()
    {
        try
        {
            return _accessibilitySettings.HighContrast;
        }
        catch
        {
            return false;
        }
    }

    private bool ReadWindowsIsDarkAppMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", writable: false);
            if (key?.GetValue("AppsUseLightTheme") is int appsUseLight)
            {
                return appsUseLight == 0;
            }
        }
        catch
        {
            // Fall back to UISettings below.
        }

        Color bg = _uiSettings.GetColorValue(UIColorType.Background);
        return bg.R < 128;
    }

    private bool ReadWindowsTransparencyEnabled()
    {
        if (_isEnergySaverActive || ResourceOptimizer.IsEnergySaverMode)
        {
            return false;
        }

        bool regTransparency = true;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", writable: false);
            if (key?.GetValue("EnableTransparency") is int enableTransparency)
            {
                regTransparency = enableTransparency != 0;
            }
        }
        catch
        {
            // Fall back to UISettings only.
        }

        return regTransparency && _uiSettings.AdvancedEffectsEnabled;
    }

    private void CancelBackdropTransition()
    {
        _backdropTransitionVersion++;

        if (_backdropAttachDelayTimer is not null)
        {
            _backdropAttachDelayTimer.Stop();
            _backdropAttachDelayTimer = null;
        }

        if (_backdropStoryboard is not null)
        {
            _backdropStoryboard.Stop();
            _backdropStoryboard = null;
        }
    }

    private void StartBackdropOpacityAnimation(double targetOpacity, int durationMs, Action onCompleted)
    {
        int version = _backdropTransitionVersion;
        double currentOpacity = BackdropFallbackLayer.Opacity;

        var anim = new DoubleAnimation
        {
            From = currentOpacity,
            To = targetOpacity,
            Duration = new Duration(TimeSpan.FromMilliseconds(durationMs)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };

        Storyboard.SetTarget(anim, BackdropFallbackLayer);
        Storyboard.SetTargetProperty(anim, "Opacity");

        var sb = new Storyboard();
        sb.Children.Add(anim);
        sb.Completed += (_, _) =>
        {
            if (_backdropTransitionVersion != version) return;
            _backdropStoryboard = null;
            BackdropFallbackLayer.Opacity = targetOpacity;
            onCompleted();
        };

        _backdropStoryboard = sb;
        sb.Begin();
    }

    private unsafe void ApplySystemVisualSettings()
    {
        // Match Windows current App Light/Dark mode accurately (even when Custom mode sets System != App).
        bool isDark = ReadWindowsIsDarkAppMode();
        _isDarkTheme = isDark;
        RootGrid.RequestedTheme = isDark ? ElementTheme.Dark : ElementTheme.Light;

        int darkAttr = isDark ? 1 : 0;
        NativeMethods.DwmSetWindowAttribute(_hwnd, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, &darkAttr, sizeof(int));

        if (_shellPreviewHost is { IsActive: true, HostHwnd: not 0 } host)
        {
            host.ApplyTheme(isDark);
        }

        ApplyDocCanvasThemeVisuals();

        // High Contrast mode: snap immediately, clear custom fallback brushes, no Mica or transitions.
        if (IsHighContrastEnabled())
        {
            CancelBackdropTransition();
            SystemBackdrop = null;
            BackdropFallbackLayer.Opacity = 0.0;
            BackdropFallbackLayer.Background = null;
            RootGrid.Background = null;
            _backdropTargetTransparency = false;
            _backdropTransitionInitialized = _isVisible;
            return;
        }

        // Keep RootGrid transparent; BackdropFallbackLayer carries the exact Windows 11
        // SolidBackgroundFillColorBase surface so Mica <-> Solid crossfades cleanly with zero DWM flash.
        RootGrid.Background = new SolidColorBrush(Colors.Transparent);
        BackdropFallbackLayer.Background = new SolidColorBrush(isDark
            ? Color.FromArgb(255, 32, 32, 32)
            : Color.FromArgb(255, 243, 243, 243));

        bool wantTransparency = ReadWindowsTransparencyEnabled() && MicaController.IsSupported();

        // Hidden window: release live GPU Mica backdrop to keep idle VRAM at zero.
        if (!_isVisible)
        {
            CancelBackdropTransition();
            SystemBackdrop = null;
            BackdropFallbackLayer.Opacity = wantTransparency ? 0.0 : 1.0;
            _backdropTargetTransparency = wantTransparency;
            _backdropTransitionInitialized = false;
            return;
        }

        // Startup / initial reveal: snap immediately with no animation.
        if (!_backdropTransitionInitialized)
        {
            CancelBackdropTransition();
            _backdropTransitionInitialized = true;
            _backdropTargetTransparency = wantTransparency;

            if (wantTransparency)
            {
                if (SystemBackdrop is not MicaBackdrop)
                {
                    SystemBackdrop = new MicaBackdrop { Kind = MicaKind.BaseAlt };
                }
                BackdropFallbackLayer.Opacity = 0.0;
            }
            else
            {
                BackdropFallbackLayer.Opacity = 1.0;
                SystemBackdrop = null;
            }
            return;
        }

        // Deduplicate repeated OS events when target transparency hasn't changed.
        if (wantTransparency == _backdropTargetTransparency)
        {
            return;
        }

        CancelBackdropTransition();
        _backdropTargetTransparency = wantTransparency;
        int version = _backdropTransitionVersion;

        if (!wantTransparency)
        {
            // Energy Saver ON / Transparency OFF (Mica -> Solid):
            // Keep SystemBackdrop attached while crossfading fallback layer to opaque (180ms CubicEase Out),
            // then detach SystemBackdrop on completion so DWM stops composing blur with zero flash.
            StartBackdropOpacityAnimation(1.0, 180, () =>
            {
                if (_backdropTransitionVersion == version)
                {
                    SystemBackdrop = null;
                }
            });
        }
        else
        {
            // Energy Saver OFF / Transparency ON (Solid -> Mica):
            // Re-attach SystemBackdrop while fallback layer is still opaque, wait ~32ms for DWM to
            // compose the first Mica frame, then crossfade fallback layer to transparent (200ms CubicEase Out).
            if (SystemBackdrop is not MicaBackdrop)
            {
                SystemBackdrop = new MicaBackdrop { Kind = MicaKind.BaseAlt };
            }

            var timer = DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(32);
            timer.IsRepeating = false;
            timer.Tick += (s, _) =>
            {
                s.Stop();
                if (_backdropTransitionVersion != version || !_isVisible || _isClosing) return;
                _backdropAttachDelayTimer = null;
                StartBackdropOpacityAnimation(0.0, 200, static () => { });
            };
            _backdropAttachDelayTimer = timer;
            timer.Start();
        }
    }

    public void OpenForFile(string filePath, nint anchorExplorerHwnd)
    {
        CancelPendingIdleTrim();
        // Temporarily lift EcoQoS while preview is active so image/PDF decoding and animations stay instant.
        ResourceOptimizer.SetEfficiencyMode(false);

        bool wasVisible = _isVisible;
        _isClosing = false;

        if (!wasVisible)
        {
            _isVisible = true;
            _isPendingReveal = true;
            _pendingAnchorHwnd = anchorExplorerHwnd;
            CenterOnTargetMonitor(anchorExplorerHwnd);
            PrepareOpenAnimationState();
        }
        else
        {
            ForceActivateWindow(_hwnd);
            RootGrid.Focus(FocusState.Programmatic);
        }

        _ = LoadFileInPlaceAsync(filePath);
    }

    private void RevealWindowIfPending()
    {
        if (!_isPendingReveal || _isClosing) return;
        _isPendingReveal = false;

        _suppressFocusLostUntilTick = Environment.TickCount64 + 350;
        ApplySystemVisualSettings();
        _appWindow.Show(true);
        SetAlwaysOnTop(_isPinned, raiseEvent: false);
        ForceActivateWindow(_hwnd);
        RootGrid.Focus(FocusState.Programmatic);
        PlayOpenAnimation();
        UpdateForegroundWinEventHook();
    }

    private static void ForceActivateWindow(nint hwnd)
    {
        if (hwnd == 0) return;

        NativeMethods.ShowWindow(hwnd, NativeMethods.SW_SHOW);
        NativeMethods.BringWindowToTop(hwnd);
        if (NativeMethods.SetForegroundWindow(hwnd) && NativeMethods.GetForegroundWindow() == hwnd)
        {
            return;
        }

        nint fgHwnd = NativeMethods.GetForegroundWindow();
        uint currentThreadId = NativeMethods.GetCurrentThreadId();
        uint fgThreadId = fgHwnd != 0 ? NativeMethods.GetWindowThreadProcessId(fgHwnd, out _) : 0;

        bool attached = false;
        if (fgThreadId != 0 && fgThreadId != currentThreadId)
        {
            attached = NativeMethods.AttachThreadInput(fgThreadId, currentThreadId, true);
        }

        try
        {
            NativeMethods.BringWindowToTop(hwnd);
            NativeMethods.SetForegroundWindow(hwnd);
            NativeMethods.SetFocus(hwnd);
        }
        finally
        {
            if (attached)
            {
                NativeMethods.AttachThreadInput(fgThreadId, currentThreadId, false);
            }
        }
    }

    public void HotSwapFile(string filePath)
    {
        if (!_isVisible || _isClosing) return;
        _ = LoadFileInPlaceAsync(filePath);
    }

    public void ClosePreview()
    {
        if (!_isVisible || _isClosing) return;
        _isClosing = true;
        bool wasPendingReveal = _isPendingReveal;
        _isPendingReveal = false;
        UpdateForegroundWinEventHook();

        CancelAllPendingLoads();
        _shellPreviewHost?.Unload();
        DisposeActiveMediaPlayer();

        if (wasPendingReveal || !_uiSettings.AnimationsEnabled || _isEnergySaverActive)
        {
            FinishHideAndCleanup();
            return;
        }

        PlayCloseAnimation(FinishHideAndCleanup);
    }

    public void ForceDestroy()
    {
        _allowRealClose = true;
        _isClosing = true;
        CancelPendingIdleTrim();
        CancelBackdropTransition();
        UpdateForegroundWinEventHook();
        CancelAllPendingLoads();
        ReleaseAllPreviewResources();
        _uiSettings.ColorValuesChanged -= OnUiSettingsChanged;
        _uiSettings.AdvancedEffectsEnabledChanged -= OnUiSettingsChanged;
        _appWindow.Changed -= OnAppWindowChanged;
        if (_xamlRootHooked && RootGrid.XamlRoot is not null)
        {
            RootGrid.XamlRoot.Changed -= OnXamlRootChanged;
        }
        Close();
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowRealClose) return;
        args.Cancel = true;
        ClosePreview();
    }

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState != WindowActivationState.Deactivated)
        {
            return;
        }

        if (!CanCloseOnFocusLost())
        {
            return;
        }

        _ = CheckFocusLostAndCloseAsync();
    }

    private async Task CheckFocusLostAndCloseAsync()
    {
        // Brief settle delay so focus hops into a hosted Shell IPreviewHandler (Word/Excel/PPT)
        // or modal dialogs (Open With / Share) do not spuriously close the preview.
        await Task.Delay(75);

        if (!CanCloseOnFocusLost())
        {
            return;
        }

        nint fg = NativeMethods.GetForegroundWindow();
        if (IsWindowPartOfPreview(fg))
        {
            return;
        }

        ClosePreview();
    }

    private void CenterOnTargetMonitor(nint anchorHwnd)
    {
        nint hMonitor = anchorHwnd != 0
            ? NativeMethods.MonitorFromWindow(anchorHwnd, NativeMethods.MONITOR_DEFAULTTONEAREST)
            : NativeMethods.MonitorFromWindow(_hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);

        var mi = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (!NativeMethods.GetMonitorInfoW(hMonitor, ref mi))
        {
            return;
        }

        double scale = GetEffectiveDpiScale(hMonitor);
        _currentDpiScale = scale;

        var work = mi.rcWork;

        // Compute DPI-aware bounds in physical pixels (640..1280 DIP wide, 460..860 DIP tall)
        // scaled naturally to the monitor's device scaling and work area.
        int minW = (int)Math.Round(640 * scale);
        int maxW = (int)Math.Round(1280 * scale);
        int minH = (int)Math.Round(460 * scale);
        int maxH = (int)Math.Round(860 * scale);

        int fitMaxW = Math.Max(320, (int)(work.Width * 0.75));
        int fitMaxH = Math.Max(240, (int)(work.Height * 0.75));

        int targetW = Math.Min(fitMaxW, Math.Clamp((int)(work.Width * 0.65), Math.Min(minW, fitMaxW), maxW));
        int targetH = Math.Min(fitMaxH, Math.Clamp((int)(work.Height * 0.75), Math.Min(minH, fitMaxH), maxH));

        int x = work.Left + (work.Width - targetW) / 2;
        int y = work.Top + (work.Height - targetH) / 2;

        _appWindow.MoveAndResize(new RectInt32(x, y, targetW, targetH));
    }

    // ---- Native GPU-Composited Open/Close Animations (120-160ms, honors AnimationsEnabled) ----

    private void PrepareOpenAnimationState()
    {
        if (!_uiSettings.AnimationsEnabled || _isEnergySaverActive)
        {
            _rootVisual.Opacity = 1f;
            _rootVisual.Scale = Vector3.One;
            return;
        }

        UpdateVisualCenterPoint();
        _rootVisual.Opacity = 0f;
        _rootVisual.Scale = new Vector3(0.96f, 0.96f, 1f);
    }

    private void PlayOpenAnimation()
    {
        if (!_uiSettings.AnimationsEnabled || _isEnergySaverActive)
        {
            _rootVisual.Opacity = 1f;
            _rootVisual.Scale = Vector3.One;
            return;
        }

        UpdateVisualCenterPoint();

        var ease = _compositor.CreateCubicBezierEasingFunction(new Vector2(0.1f, 0.9f), new Vector2(0.2f, 1.0f));
        var duration = TimeSpan.FromMilliseconds(145);

        var opacityAnim = _compositor.CreateScalarKeyFrameAnimation();
        opacityAnim.InsertKeyFrame(0f, 0f);
        opacityAnim.InsertKeyFrame(1f, 1f, ease);
        opacityAnim.Duration = duration;

        var scaleAnim = _compositor.CreateVector3KeyFrameAnimation();
        scaleAnim.InsertKeyFrame(0f, new Vector3(0.96f, 0.96f, 1f));
        scaleAnim.InsertKeyFrame(1f, Vector3.One, ease);
        scaleAnim.Duration = duration;

        _rootVisual.StartAnimation(nameof(Visual.Opacity), opacityAnim);
        _rootVisual.StartAnimation(nameof(Visual.Scale), scaleAnim);
    }

    private void PlayCloseAnimation(Action onCompleted)
    {
        UpdateVisualCenterPoint();

        var ease = _compositor.CreateCubicBezierEasingFunction(new Vector2(0.4f, 0.0f), new Vector2(1.0f, 1.0f));
        var duration = TimeSpan.FromMilliseconds(120);

        var batch = _compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        batch.Completed += (_, _) => DispatcherQueue.TryEnqueue(() => onCompleted());

        var opacityAnim = _compositor.CreateScalarKeyFrameAnimation();
        opacityAnim.InsertKeyFrame(1f, 0f, ease);
        opacityAnim.Duration = duration;

        var scaleAnim = _compositor.CreateVector3KeyFrameAnimation();
        scaleAnim.InsertKeyFrame(1f, new Vector3(0.96f, 0.96f, 1f), ease);
        scaleAnim.Duration = duration;

        _rootVisual.StartAnimation(nameof(Visual.Opacity), opacityAnim);
        _rootVisual.StartAnimation(nameof(Visual.Scale), scaleAnim);
        batch.End();
    }

    private void UpdateVisualCenterPoint()
    {
        float w = (float)(RootGrid.ActualWidth > 0 ? RootGrid.ActualWidth : _appWindow.Size.Width);
        float h = (float)(RootGrid.ActualHeight > 0 ? RootGrid.ActualHeight : _appWindow.Size.Height);
        _rootVisual.CenterPoint = new Vector3(w * 0.5f, h * 0.5f, 0f);
    }

    private void FinishHideAndCleanup()
    {
        _isVisible = false;
        _isPendingReveal = false;
        _pendingAnchorHwnd = 0;
        _isClosing = false;
        if (_isPinned)
        {
            VirtualDesktopPinService.SetPinnedOnAllDesktops(_hwnd, false);
        }
        _appWindow.Hide();
        _rootVisual.Opacity = 1f;
        _rootVisual.Scale = Vector3.One;

        // Release GPU Mica backdrop surfaces while hidden so idle VRAM/GPU usage drops to zero.
        CancelBackdropTransition();
        _backdropTransitionInitialized = false;
        SystemBackdrop = null;
        ReleaseAllPreviewResources();

        // Return to Windows 11 Efficiency Mode (EcoQoS) and schedule one-shot RAM trim.
        ResourceOptimizer.SetEfficiencyMode(true);
        ScheduleIdleMemoryTrim();

        PreviewClosed?.Invoke(this, EventArgs.Empty);
    }

    private void ScheduleIdleMemoryTrim()
    {
        CancelPendingIdleTrim();
        var cts = new CancellationTokenSource();
        _idleTrimCts = cts;
        var ct = cts.Token;
        int delayMs = _isEnergySaverActive ? 150 : 500;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
                if (!ct.IsCancellationRequested)
                {
                    ResourceOptimizer.TrimMemoryToIdleBaseline();
                }
            }
            catch (OperationCanceledException)
            {
            }
        }, ct);
    }

    private void CancelPendingIdleTrim()
    {
        var cts = Interlocked.Exchange(ref _idleTrimCts, null);
        if (cts is not null)
        {
            cts.Cancel();
            cts.Dispose();
        }
    }

    // ---- File Loading & Hot-Swapping ----

    private async Task LoadFileInPlaceAsync(string filePath)
    {
        CancelAllPendingLoads();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        var ct = cts.Token;

        ReleaseAllPreviewResources();

        _currentFilePath = filePath;
        TitleFileName.Text = Path.GetFileName(filePath);
        if (string.IsNullOrEmpty(TitleFileName.Text))
        {
            TitleFileName.Text = filePath;
        }
        DetailsLeftText.Text = "Loading...";
        DetailsRightText.Text = string.Empty;

        // Delay showing ProgressRing by 120ms so fast scrubbing never flickers a spinner.
        var spinnerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ = ShowSpinnerDelayedAsync(spinnerCts.Token);

        try
        {
            var kind = FileDetailsService.ClassifyPath(filePath);
            var details = await Task.Run(() => FileDetailsService.GetFileDetails(filePath), ct);
            ct.ThrowIfCancellationRequested();

            _currentDetails = details;
            TitleFileName.Text = details.FileName;
            OpenWithButton.IsEnabled = !details.IsDirectory;
            ShareButton.IsEnabled = !details.IsDirectory;
            UpdateDetailsStrip(details, extraMetric: null);

            // Load crisp 16px titlebar shell icon off UI thread
            var smallIcon = await Task.Run(() => FileDetailsService.ExtractShellIconBgra(filePath, details.IsDirectory, largeIcon: false), ct);
            if (!ct.IsCancellationRequested && smallIcon is { } ic)
            {
                TitleFileIcon.Source = FileDetailsService.CreateWriteableBitmapFromBgra(ic.Pixels, ic.Width, ic.Height);
            }

            switch (kind)
            {
                case PreviewKind.Svg:
                    await LoadSvgAsync(filePath, details, ct);
                    break;
                case PreviewKind.Image:
                    await LoadImageAsync(filePath, details, ct);
                    break;
                case PreviewKind.Video:
                    await LoadVideoAsync(filePath, details, ct);
                    break;
                case PreviewKind.Audio:
                    await LoadAudioAsync(filePath, details, ct);
                    break;
                case PreviewKind.Pdf:
                    await LoadPdfAsync(filePath, details, ct);
                    break;
                case PreviewKind.Text:
                    await LoadTextAsync(filePath, details, ct);
                    break;
                case PreviewKind.Office:
                    await LoadOfficeAsync(filePath, details, ct);
                    break;
                case PreviewKind.Archive:
                    await LoadArchiveAsync(filePath, details, ct);
                    break;
                case PreviewKind.Font:
                    await LoadFontAsync(filePath, details, ct);
                    break;
                case PreviewKind.Folder:
                case PreviewKind.Summary:
                default:
                    await LoadSummaryAsync(filePath, details, ct);
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            // Expected during rapid arrow-key scrubbing or immediate close.
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested && _currentDetails is not null)
            {
                await LoadSummaryAsync(filePath, _currentDetails, CancellationToken.None, errorNote: ex.Message);
            }
        }
        finally
        {
            spinnerCts.Cancel();
            spinnerCts.Dispose();
            if (!ct.IsCancellationRequested)
            {
                LoadingRing.IsActive = false;
                LoadingRing.Visibility = Visibility.Collapsed;
                RevealWindowIfPending();
            }
        }
    }

    private async Task ShowSpinnerDelayedAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(120, ct);
            if (!ct.IsCancellationRequested)
            {
                LoadingRing.Visibility = Visibility.Visible;
                LoadingRing.IsActive = true;
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private (int PixelWidth, int PixelHeight) GetViewportPixelBounds()
    {
        double scale = GetEffectiveDpiScale();

        // Compute exact physical viewport pixels so 1080p stays lean while HiDPI (150%/200%/4K) stays sharp.
        int pxW = ViewportHost.ActualWidth > 100
            ? (int)Math.Ceiling((ViewportHost.ActualWidth - 24) * scale)
            : Math.Max(320, _appWindow.ClientSize.Width - (int)Math.Round(24 * scale));

        int pxH = ViewportHost.ActualHeight > 100
            ? (int)Math.Ceiling((ViewportHost.ActualHeight - 24) * scale)
            : Math.Max(240, _appWindow.ClientSize.Height - (int)Math.Round(96 * scale));

        int capW = _isEnergySaverActive ? 1600 : 2560;
        int capH = _isEnergySaverActive ? 1000 : 1600;
        return (Math.Clamp(pxW, 320, capW), Math.Clamp(pxH, 240, capH));
    }

    private async Task LoadSvgAsync(string filePath, FileDetailsInfo details, CancellationToken ct)
    {
        var (maxW, maxH) = GetViewportPixelBounds();
        var svg = new SvgImageSource
        {
            RasterizePixelWidth = maxW,
            RasterizePixelHeight = maxH,
        };

        var file = await StorageFile.GetFileFromPathAsync(filePath).AsTask(ct);
        using var stream = await file.OpenReadAsync().AsTask(ct);
        ct.ThrowIfCancellationRequested();

        var status = await svg.SetSourceAsync(stream).AsTask(ct);
        if (status != SvgImageSourceLoadStatus.Success)
        {
            throw new InvalidOperationException($"SVG load status: {status}");
        }

        ShowOnlyPanel(ImagePanel);
        AutoResizeToFixedDip(760, 560);
        PreviewImage.Source = svg;
        UpdateDetailsStrip(details, "Vector SVG");
    }

    private nint GetActiveMonitorHandle()
    {
        nint anchor = _isPendingReveal && _pendingAnchorHwnd != 0 ? _pendingAnchorHwnd : _hwnd;
        return NativeMethods.MonitorFromWindow(anchor, NativeMethods.MONITOR_DEFAULTTONEAREST);
    }

    private (int PixelWidth, int PixelHeight) GetAutoResizeMaxDecodeBounds()
    {
        nint hMonitor = GetActiveMonitorHandle();
        var mi = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (!NativeMethods.GetMonitorInfoW(hMonitor, ref mi))
        {
            return GetViewportPixelBounds();
        }

        double scale = GetEffectiveDpiScale(hMonitor);
        int maxW = Math.Max(320, (int)(mi.rcWork.Width * 0.75) - (int)Math.Round(24 * scale));
        int maxH = Math.Max(240, (int)(mi.rcWork.Height * 0.75) - (int)Math.Round(92 * scale));
        int capW = _isEnergySaverActive ? 1600 : 2560;
        int capH = _isEnergySaverActive ? 1000 : 1600;
        return (Math.Clamp(maxW, 320, capW), Math.Clamp(maxH, 240, capH));
    }

    private void AutoResizeToMediaDimensions(double contentWidthPx, double contentHeightPx, double chromeDipX, double chromeDipY, double minDipW, double minDipH)
    {
        if (!_autoResizeToContent || !_isVisible || _isClosing) return;
        if (contentWidthPx <= 0 || contentHeightPx <= 0) return;

        nint hMonitor = GetActiveMonitorHandle();
        var mi = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (!NativeMethods.GetMonitorInfoW(hMonitor, ref mi)) return;

        double scale = GetEffectiveDpiScale(hMonitor);
        var work = mi.rcWork;

        int maxWinW = Math.Max(200, (int)(work.Width * 0.75));
        int maxWinH = Math.Max(200, (int)(work.Height * 0.75));

        int chromeW = (int)Math.Round(chromeDipX * scale);
        int chromeH = (int)Math.Round(chromeDipY * scale);

        int availW = Math.Max(120, maxWinW - chromeW);
        int availH = Math.Max(100, maxWinH - chromeH);

        // Preserve exact aspect ratio without upscaling small images past natural resolution.
        double fitScale = Math.Min(1.0, Math.Min(availW / contentWidthPx, availH / contentHeightPx));
        int fitW = Math.Max(1, (int)Math.Round(contentWidthPx * fitScale));
        int fitH = Math.Max(1, (int)Math.Round(contentHeightPx * fitScale));

        int minWinW = Math.Min(maxWinW, (int)Math.Round(minDipW * scale));
        int minWinH = Math.Min(maxWinH, (int)Math.Round(minDipH * scale));

        int targetW = Math.Clamp(fitW + chromeW, minWinW, maxWinW);
        int targetH = Math.Clamp(fitH + chromeH, minWinH, maxWinH);

        MoveAndResizeCentered(targetW, targetH, work);
    }

    private void AutoResizeToFixedDip(double dipWidth, double dipHeight)
    {
        if (!_autoResizeToContent || !_isVisible || _isClosing) return;

        nint hMonitor = GetActiveMonitorHandle();
        var mi = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (!NativeMethods.GetMonitorInfoW(hMonitor, ref mi)) return;

        double scale = GetEffectiveDpiScale(hMonitor);
        var work = mi.rcWork;

        int maxWinW = Math.Max(200, (int)(work.Width * 0.75));
        int maxWinH = Math.Max(200, (int)(work.Height * 0.75));

        int targetW = Math.Clamp((int)Math.Round(dipWidth * scale), 300, maxWinW);
        int targetH = Math.Clamp((int)Math.Round(dipHeight * scale), 220, maxWinH);

        MoveAndResizeCentered(targetW, targetH, work);
    }

    private void AutoResizeToGenerousReadingSize()
    {
        if (!_autoResizeToContent || !_isVisible || _isClosing) return;

        nint hMonitor = GetActiveMonitorHandle();
        var mi = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (!NativeMethods.GetMonitorInfoW(hMonitor, ref mi)) return;

        var work = mi.rcWork;
        int targetW = Math.Max(480, (int)(work.Width * 0.75));
        int targetH = Math.Max(360, (int)(work.Height * 0.75));

        MoveAndResizeCentered(targetW, targetH, work);
    }

    private void MoveAndResizeCentered(int targetW, int targetH, NativeMethods.RECT work)
    {
        int curCenterX;
        int curCenterY;
        if (_isPendingReveal || _appWindow.Size.Width <= 0)
        {
            curCenterX = work.Left + work.Width / 2;
            curCenterY = work.Top + work.Height / 2;
        }
        else
        {
            curCenterX = _appWindow.Position.X + _appWindow.Size.Width / 2;
            curCenterY = _appWindow.Position.Y + _appWindow.Size.Height / 2;

            if (curCenterX < work.Left || curCenterX > work.Right || curCenterY < work.Top || curCenterY > work.Bottom)
            {
                curCenterX = work.Left + work.Width / 2;
                curCenterY = work.Top + work.Height / 2;
            }
        }

        int x = Math.Clamp(curCenterX - targetW / 2, work.Left, Math.Max(work.Left, work.Right - targetW));
        int y = Math.Clamp(curCenterY - targetH / 2, work.Top, Math.Max(work.Top, work.Bottom - targetH));

        _appWindow.MoveAndResize(new RectInt32(x, y, targetW, targetH));
    }

    private async Task LoadImageAsync(string filePath, FileDetailsInfo details, CancellationToken ct)
    {
        var (maxW, maxH) = _autoResizeToContent ? GetAutoResizeMaxDecodeBounds() : GetViewportPixelBounds();
        var decoded = await ImagePreviewDecoder.DecodeAsync(filePath, maxW, maxH, ct, lowPower: _isEnergySaverActive);
        ct.ThrowIfCancellationRequested();

        ShowOnlyPanel(ImagePanel);
        AutoResizeToMediaDimensions(decoded.NaturalWidth, decoded.NaturalHeight, chromeDipX: 24, chromeDipY: 92, minDipW: 380, minDipH: 260);

        if (decoded.UseAnimatedBitmapImage)
        {
            var bmp = new BitmapImage
            {
                DecodePixelWidth = decoded.DecodedWidth,
                DecodePixelHeight = decoded.DecodedHeight,
                DecodePixelType = DecodePixelType.Physical,
            };
            var file = await StorageFile.GetFileFromPathAsync(filePath).AsTask(ct);
            using var stream = await file.OpenReadAsync().AsTask(ct);
            ct.ThrowIfCancellationRequested();
            await bmp.SetSourceAsync(stream).AsTask(ct);
            PreviewImage.Source = bmp;
        }
        else if (decoded.BgraPixels is not null)
        {
            PreviewImage.Source = FileDetailsService.CreateWriteableBitmapFromBgra(
                decoded.BgraPixels,
                decoded.DecodedWidth,
                decoded.DecodedHeight);
        }

        UpdateDetailsStrip(details, $"{decoded.NaturalWidth} × {decoded.NaturalHeight} px");
    }

    private async Task LoadVideoAsync(string filePath, FileDetailsInfo details, CancellationToken ct)
    {
        var file = await StorageFile.GetFileFromPathAsync(filePath).AsTask(ct);
        var props = await file.Properties.GetVideoPropertiesAsync().AsTask(ct);
        ct.ThrowIfCancellationRequested();

        ShowOnlyPanel(VideoPanel);

        double vidW = props.Width;
        double vidH = props.Height;
        if (props.Orientation is Windows.Storage.FileProperties.VideoOrientation.Rotate90
            or Windows.Storage.FileProperties.VideoOrientation.Rotate270)
        {
            (vidW, vidH) = (vidH, vidW);
        }
        if (vidW > 0 && vidH > 0)
        {
            AutoResizeToMediaDimensions(vidW, vidH, chromeDipX: 0, chromeDipY: 68, minDipW: 420, minDipH: 260);
        }

        var player = new MediaPlayer { AutoPlay = _autoPlayMedia };
        var mpe = new MediaPlayerElement
        {
            AreTransportControlsEnabled = true,
            Stretch = Stretch.Uniform,
            AutoPlay = _autoPlayMedia,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        mpe.SetMediaPlayer(player);
        player.Source = MediaSource.CreateFromStorageFile(file);
        if (_autoPlayMedia)
        {
            player.Play();
        }

        _activeMediaPlayer = player;
        _activeMediaElement = mpe;
        VideoPanel.Children.Add(mpe);

        var metrics = new List<string>();
        if (props.Width > 0 && props.Height > 0) metrics.Add($"{props.Width} × {props.Height}");
        if (props.Duration > TimeSpan.Zero) metrics.Add(FormatDuration(props.Duration));
        UpdateDetailsStrip(details, metrics.Count > 0 ? string.Join(" · ", metrics) : null);
    }

    private async Task LoadAudioAsync(string filePath, FileDetailsInfo details, CancellationToken ct)
    {
        var meta = await AudioMetadataLoader.LoadAsync(filePath, ct);
        var file = await StorageFile.GetFileFromPathAsync(filePath).AsTask(ct);
        ct.ThrowIfCancellationRequested();

        ShowOnlyPanel(AudioPanel);
        AutoResizeToFixedDip(dipWidth: 540, dipHeight: 380);

        AudioTitleText.Text = meta.Title;
        AudioArtistText.Text = meta.Artist;

        var subParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(meta.Album)) subParts.Add(meta.Album);
        if (meta.Year > 0) subParts.Add(meta.Year.ToString());
        if (meta.BitrateKbps > 0) subParts.Add($"{meta.BitrateKbps} kbps");
        AudioAlbumText.Text = string.Join(" · ", subParts);

        if (meta.AlbumArt is not null)
        {
            AudioAlbumArt.Source = meta.AlbumArt;
            AudioAlbumArt.Visibility = Visibility.Visible;
            AudioDefaultGlyph.Visibility = Visibility.Collapsed;
        }
        else
        {
            AudioAlbumArt.Source = null;
            AudioAlbumArt.Visibility = Visibility.Collapsed;
            AudioDefaultGlyph.Visibility = Visibility.Visible;
        }

        var player = new MediaPlayer { AutoPlay = _autoPlayMedia };
        var mpe = new MediaPlayerElement
        {
            AreTransportControlsEnabled = true,
            AutoPlay = _autoPlayMedia,
            Height = 68,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        mpe.TransportControls.IsCompact = true;
        mpe.TransportControls.IsZoomButtonVisible = false;
        mpe.SetMediaPlayer(player);
        player.Source = MediaSource.CreateFromStorageFile(file);
        if (_autoPlayMedia)
        {
            player.Play();
        }

        _activeMediaPlayer = player;
        _activeMediaElement = mpe;
        AudioPlayerHost.Children.Add(mpe);

        var metrics = new List<string>();
        if (meta.Duration > TimeSpan.Zero) metrics.Add(FormatDuration(meta.Duration));
        if (meta.BitrateKbps > 0) metrics.Add($"{meta.BitrateKbps} kbps");
        UpdateDetailsStrip(details, metrics.Count > 0 ? string.Join(" · ", metrics) : null);
    }

    private async Task LoadPdfAsync(string filePath, FileDetailsInfo details, CancellationToken ct)
    {
        var (maxW, maxH) = GetViewportPixelBounds();
        var session = new PdfPreviewSession();
        _pdfSession = session;

        var firstPage = await session.OpenAndRenderFirstPageAsync(filePath, maxW, maxH, ct);
        ct.ThrowIfCancellationRequested();

        ShowOnlyPanel(PdfPanel);
        AutoResizeToGenerousReadingSize();
        PdfScrollViewer.ChangeView(0, 0, 1.0f, disableAnimation: true);
        ApplyPdfPageResult(firstPage, details);
    }

    private void ApplyPdfPageResult(PdfPageRenderResult page, FileDetailsInfo details)
    {
        PdfPageImage.Source = FileDetailsService.CreateWriteableBitmapFromBgra(page.BgraPixels, page.Width, page.Height);
        PdfPageIndicator.Text = $"Page {page.PageIndex + 1} of {page.PageCount}";
        PdfPrevButton.IsEnabled = page.PageIndex > 0;
        PdfNextButton.IsEnabled = page.PageIndex < page.PageCount - 1;
        UpdateDetailsStrip(details, $"{page.PageCount} {(page.PageCount == 1 ? "page" : "pages")}");
    }

    private async void NavigatePdfPageAsync(int delta)
    {
        if (_pdfSession is null || _currentDetails is null) return;
        int next = Math.Clamp(_pdfSession.CurrentPageIndex + delta, 0, Math.Max(0, _pdfSession.PageCount - 1));
        if (next == _pdfSession.CurrentPageIndex) return;

        _auxCts?.Cancel();
        _auxCts?.Dispose();
        _auxCts = new CancellationTokenSource();
        var ct = _auxCts.Token;

        try
        {
            var result = await _pdfSession.RenderPageAsync(next, ct);
            if (!ct.IsCancellationRequested && result is not null && _currentDetails is not null)
            {
                ApplyPdfPageResult(result, _currentDetails);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task LoadTextAsync(string filePath, FileDetailsInfo details, CancellationToken ct)
    {
        var data = await TextPreviewLoader.LoadInitialAsync(filePath, ct);
        ct.ThrowIfCancellationRequested();

        ShowOnlyPanel(TextPanel);
        AutoResizeToGenerousReadingSize();
        ApplyTextData(data, details);
    }

    private void ApplyTextData(TextPreviewData data, FileDetailsInfo details)
    {
        TextPreviewBox.Text = data.Content;
        if (data.IsTruncated)
        {
            TextTruncatedInfo.Text = $"Showing first {ArchiveEntryInfo.FormatByteSize(data.LoadedBytes)} of {ArchiveEntryInfo.FormatByteSize(data.TotalBytes)}";
            TextTruncatedBanner.Visibility = Visibility.Visible;
            LoadRestTextButton.IsEnabled = true;
        }
        else
        {
            TextTruncatedBanner.Visibility = Visibility.Collapsed;
        }

        string lineSuffix = data.IsTruncated ? $"{data.LineCount:N0}+ lines" : $"{data.LineCount:N0} lines";
        UpdateDetailsStrip(details, $"{data.EncodingName} · {lineSuffix}");
    }

    private async Task LoadOfficeAsync(string filePath, FileDetailsInfo details, CancellationToken ct)
    {
        string ext = Path.GetExtension(filePath).ToLowerInvariant();

        // 1. Word (.docx/.docm): render natively in true Pages Mode with smooth WIC-decoded images
        //    (avoids WINWORD.EXE previewer's choppy continuous/Web scroll mode; Native Word toggle remains available).
        if (ext is ".docx" or ".docm")
        {
            var data = await OfficePreviewLoader.LoadAsync(filePath, ct);
            ct.ThrowIfCancellationRequested();

            if (data.WordPages is { Count: > 0 } wordPages)
            {
                _currentWordPages = wordPages;
                _currentWordPageIndex = 0;
                ShowOnlyPanel(WordDocumentPanel);
                AutoResizeToGenerousReadingSize();

                var metaParts = new List<string>();
                if (!string.IsNullOrWhiteSpace(data.Title)) metaParts.Add(data.Title);
                if (!string.IsNullOrWhiteSpace(data.Author)) metaParts.Add(data.Author);
                if (!string.IsNullOrWhiteSpace(data.UnitCountLabel)) metaParts.Add(data.UnitCountLabel);
                WordHeaderMetaText.Text = metaParts.Count > 0 ? string.Join(" · ", metaParts) : "Word Document (Pages Mode)";
                WordNativeButton.Visibility = data.CanUseShellPreviewHandler ? Visibility.Visible : Visibility.Collapsed;
                ApplyDocCanvasThemeVisuals();

                await RenderCurrentWordPageAsync(filePath, details, ct);
                return;
            }
        }

        // 2. Excel (.xlsx/.xlsm): render in UI-virtualized native Spreadsheet Grid (instant, crash-proof,
        //    sheet tabs; Native Excel toggle remains available for full charts/formatting).
        if (ext is ".xlsx" or ".xlsm")
        {
            var data = await OfficePreviewLoader.LoadAsync(filePath, ct);
            ct.ThrowIfCancellationRequested();

            if (data.Sheets is { Count: > 0 } sheets)
            {
                _currentSheets = sheets;
                _currentSheetIndex = 0;
                ShowOnlyPanel(SpreadsheetPanel);
                AutoResizeToGenerousReadingSize();

                var metaParts = new List<string> { data.DocumentKind };
                if (!string.IsNullOrWhiteSpace(data.Author)) metaParts.Add(data.Author);
                if (!string.IsNullOrWhiteSpace(data.UnitCountLabel)) metaParts.Add(data.UnitCountLabel);
                SpreadsheetHeaderText.Text = string.Join(" · ", metaParts);
                ExcelNativeButton.Visibility = data.CanUseShellPreviewHandler ? Visibility.Visible : Visibility.Collapsed;
                ApplyDocCanvasThemeVisuals();

                RenderSpreadsheetTabsAndGrid(details);
                return;
            }
        }

        // 3. PowerPoint (.pptx/.ppt/.pptm/.ppsx) & legacy binary Office (.doc/.xls/.xlsb):
        //    try native Windows Shell IPreviewHandler first, then rich visual fallback.
        bool shellHandlerAttempted = false;
        if (ShellPreviewHandlerHost.HasPreviewHandler(ext))
        {
            shellHandlerAttempted = true;
            await Task.Yield();
            ct.ThrowIfCancellationRequested();

            if (await TryActivateShellPreviewHandlerAsync(filePath, ct))
            {
                UpdateDetailsStrip(details, "Native Office Preview");
                return;
            }
        }

        if (ext is ".pptx" or ".pptm" or ".ppsx")
        {
            var data = await OfficePreviewLoader.LoadAsync(filePath, ct);
            ct.ThrowIfCancellationRequested();

            bool blockedByMotw = shellHandlerAttempted && ShellPreviewHandlerHost.HasMarkOfTheWeb(filePath);
            if (data.Slides is { Count: > 0 } slides)
            {
                _currentSlides = slides;
                _currentSlideIndex = 0;
                ShowOnlyPanel(SlideDeckPanel);
                AutoResizeToGenerousReadingSize();

                if (blockedByMotw)
                {
                    SlideNoticeText.Text = "Windows Protected View blocked Microsoft PowerPoint preview (downloaded file). Showing slide preview — unblock in Properties for full PowerPoint rendering.";
                    SlideNoticeBanner.Visibility = Visibility.Visible;
                }
                else
                {
                    SlideNoticeBanner.Visibility = Visibility.Collapsed;
                }

                await RenderCurrentSlideAsync(filePath, details, ct);
                return;
            }
        }

        await LoadSummaryAsync(filePath, details, ct);
    }

    private async Task RenderCurrentWordPageAsync(string filePath, FileDetailsInfo details, CancellationToken ct)
    {
        if (_currentWordPages is null || _currentWordPages.Count == 0) return;

        int idx = Math.Clamp(_currentWordPageIndex, 0, _currentWordPages.Count - 1);
        _currentWordPageIndex = idx;
        var page = _currentWordPages[idx];

        WordPageIndicator.Text = $"Page {page.PageNumber} of {_currentWordPages.Count}";
        WordPrevButton.IsEnabled = idx > 0;
        WordNextButton.IsEnabled = idx < _currentWordPages.Count - 1;
        WordPageScrollViewer.ChangeView(0, 0, 1.0f, disableAnimation: true);

        WordPageContentStack.Children.Clear();
        var (maxW, maxH) = GetViewportPixelBounds();
        int imgCapW = Math.Min(maxW, _isEnergySaverActive ? 960 : 1280);
        int imgCapH = Math.Min(maxH, _isEnergySaverActive ? 720 : 960);

        var borderBrush = Application.Current.Resources.TryGetValue("DividerStrokeColorDefaultBrush", out object? bObj) && bObj is Brush bb
            ? bb
            : new SolidColorBrush(Colors.Gray);

        foreach (var block in page.Blocks)
        {
            ct.ThrowIfCancellationRequested();

            if (block.Kind == WordBlockKind.Image && !string.IsNullOrEmpty(block.MediaEntryPath))
            {
                try
                {
                    var decoded = await OfficePreviewLoader.LoadEmbeddedMediaImageAsync(
                        filePath,
                        block.MediaEntryPath,
                        imgCapW,
                        imgCapH,
                        ct);

                    if (!ct.IsCancellationRequested && decoded is { } img)
                    {
                        var imageControl = new Image
                        {
                            Source = FileDetailsService.CreateWriteableBitmapFromBgra(img.BgraPixels, img.Width, img.Height),
                            Stretch = Stretch.Uniform,
                            MaxHeight = 520,
                            HorizontalAlignment = HorizontalAlignment.Center,
                        };
                        WordPageContentStack.Children.Add(imageControl);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // Skip unsupported legacy vector images (e.g. EMF/WMF).
                }
            }
            else if (block.Kind == WordBlockKind.TableRow && block.TableCells is { Count: > 0 } cells)
            {
                var rowGrid = new Grid { ColumnSpacing = 8 };
                for (int c = 0; c < cells.Count; c++)
                {
                    rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    var cellText = new TextBlock
                    {
                        Text = cells[c],
                        FontSize = 12.5,
                        TextWrapping = TextWrapping.Wrap,
                        IsTextSelectionEnabled = true,
                    };
                    Grid.SetColumn(cellText, c);
                    rowGrid.Children.Add(cellText);
                }

                WordPageContentStack.Children.Add(new Border
                {
                    BorderBrush = borderBrush,
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    Padding = new Thickness(6, 5, 6, 5),
                    Child = rowGrid,
                });
            }
            else
            {
                var tb = new TextBlock
                {
                    Text = block.Text,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true,
                    FontSize = block.Kind switch
                    {
                        WordBlockKind.Heading1 => 22,
                        WordBlockKind.Heading2 => 17,
                        WordBlockKind.Heading3 => 14.5,
                        _ => 13.5,
                    },
                    FontWeight = block.Kind is WordBlockKind.Heading1 or WordBlockKind.Heading2 or WordBlockKind.Heading3
                        ? Microsoft.UI.Text.FontWeights.SemiBold
                        : Microsoft.UI.Text.FontWeights.Normal,
                    LineHeight = block.Kind == WordBlockKind.Paragraph ? 21 : 0,
                    Margin = block.Kind switch
                    {
                        WordBlockKind.Heading1 => new Thickness(0, 6, 0, 2),
                        WordBlockKind.Heading2 => new Thickness(0, 4, 0, 2),
                        _ => new Thickness(0),
                    },
                };
                WordPageContentStack.Children.Add(tb);
            }
        }

        UpdateDetailsStrip(details, $"Page {page.PageNumber} of {_currentWordPages.Count}");
    }

    private async void NavigateWordPageAsync(int delta)
    {
        if (_currentWordPages is null || _currentWordPages.Count == 0 || _currentDetails is null || string.IsNullOrEmpty(_currentFilePath))
        {
            return;
        }

        int next = Math.Clamp(_currentWordPageIndex + delta, 0, _currentWordPages.Count - 1);
        if (next == _currentWordPageIndex) return;
        _currentWordPageIndex = next;

        _auxCts?.Cancel();
        _auxCts?.Dispose();
        _auxCts = new CancellationTokenSource();
        try
        {
            await RenderCurrentWordPageAsync(_currentFilePath, _currentDetails, _auxCts.Token);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private bool IsDocCanvasLight()
    {
        if (_docCanvasThemeOverride.HasValue)
        {
            return _docCanvasThemeOverride.Value == ElementTheme.Light;
        }
        return !_isDarkTheme;
    }

    private void ApplyDocCanvasThemeVisuals()
    {
        bool lightCanvas = IsDocCanvasLight();
        var canvasTheme = lightCanvas ? ElementTheme.Light : ElementTheme.Dark;

        // Word paper surface toggles Light/Dark while keeping outer scrollbars matched to Windows theme.
        WordPageCardBorder.RequestedTheme = canvasTheme;
        WordPageCardBorder.Background = new SolidColorBrush(lightCanvas
            ? Color.FromArgb(255, 255, 255, 255)
            : Color.FromArgb(255, 31, 31, 31));
        WordPageCardBorder.BorderBrush = new SolidColorBrush(lightCanvas
            ? Color.FromArgb(255, 218, 218, 218)
            : Color.FromArgb(255, 58, 58, 58));

        // Update toggle button labels & icons (offer opposite mode to switch to).
        WordThemeToggleIcon.Glyph = lightCanvas ? "\uE708" : "\uE706";
        WordThemeToggleLabel.Text = lightCanvas ? "Dark Page" : "Light Page";

        ExcelThemeToggleIcon.Glyph = lightCanvas ? "\uE708" : "\uE706";
        ExcelThemeToggleLabel.Text = lightCanvas ? "Dark Sheet" : "Light Sheet";

        // Excel sheet surface toggles Light/Dark while SpreadsheetListView's outer ScrollBar keeps Windows theme.
        SpreadsheetHeaderRow.RequestedTheme = canvasTheme;
        SpreadsheetHeaderRow.Background = new SolidColorBrush(lightCanvas
            ? Color.FromArgb(255, 243, 243, 243)
            : Color.FromArgb(255, 38, 38, 38));

        if (SpreadsheetPanel.Visibility == Visibility.Visible && _currentDetails is not null && _activeSpreadsheetSheet is not null)
        {
            RenderSpreadsheetTabsAndGrid(_currentDetails);
        }
    }

    private void DocCanvasThemeToggle_Click(object sender, RoutedEventArgs e)
    {
        bool currentlyLight = IsDocCanvasLight();
        _docCanvasThemeOverride = currentlyLight ? ElementTheme.Dark : ElementTheme.Light;
        ApplyDocCanvasThemeVisuals();
    }

    private void RenderSpreadsheetTabsAndGrid(FileDetailsInfo details)
    {
        if (_currentSheets is null || _currentSheets.Count == 0) return;

        bool lightCanvas = IsDocCanvasLight();
        var canvasTheme = lightCanvas ? ElementTheme.Light : ElementTheme.Dark;

        SheetTabsPanel.Children.Clear();
        for (int i = 0; i < _currentSheets.Count; i++)
        {
            int idx = i;
            var btn = new Button
            {
                Content = _currentSheets[i].Name,
                FontSize = 12,
                Padding = new Thickness(10, 4, 10, 4),
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(i == _currentSheetIndex ? 1 : 0),
            };
            btn.Click += (_, _) =>
            {
                _currentSheetIndex = idx;
                RenderSpreadsheetTabsAndGrid(details);
            };
            SheetTabsPanel.Children.Add(btn);
        }

        var sheet = _currentSheets[Math.Clamp(_currentSheetIndex, 0, _currentSheets.Count - 1)];
        _activeSpreadsheetSheet = sheet;

        var borderBrush = new SolidColorBrush(lightCanvas
            ? Color.FromArgb(255, 214, 214, 214)
            : Color.FromArgb(255, 58, 58, 58));
        var headerBg = new SolidColorBrush(lightCanvas
            ? Color.FromArgb(255, 243, 243, 243)
            : Color.FromArgb(255, 38, 38, 38));
        var headerInk = new SolidColorBrush(lightCanvas
            ? Color.FromArgb(255, 32, 32, 32)
            : Color.FromArgb(255, 235, 235, 235));

        // Build column letter header bar (Row # + A..Z) inside ListView.Header so it scrolls horizontally in lockstep.
        SpreadsheetHeaderRow.RequestedTheme = canvasTheme;
        SpreadsheetHeaderRow.Background = headerBg;
        SpreadsheetHeaderRow.Children.Clear();
        SpreadsheetHeaderRow.Children.Add(CreateFixedHeaderCell(string.Empty, 44, borderBrush, headerBg, headerInk));
        for (int c = 0; c < sheet.ColumnCount; c++)
        {
            int w = c < sheet.ColumnWidths.Length ? sheet.ColumnWidths[c] : 96;
            SpreadsheetHeaderRow.Children.Add(CreateFixedHeaderCell(GetExcelColumnLabel(c), w, borderBrush, headerBg, headerInk));
        }

        // Bind row indices to UI-virtualized ListView (ContentTemplateRoot is a recycled StackPanel).
        SpreadsheetListView.ItemsSource = null;
        SpreadsheetListView.ItemsSource = Enumerable.Range(0, sheet.Rows.Count).ToList();

        string rowLabel = sheet.IsTruncated ? $"{sheet.TotalRowsParsed}+ rows" : $"{sheet.TotalRowsParsed} rows";
        UpdateDetailsStrip(details, $"{_currentSheets.Count} {(_currentSheets.Count == 1 ? "sheet" : "sheets")} · {sheet.Name} ({rowLabel})");
    }

    private void SpreadsheetListView_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || _activeSpreadsheetSheet is null || args.Item is not int rowIndex)
        {
            return;
        }

        var sheet = _activeSpreadsheetSheet;
        if (rowIndex < 0 || rowIndex >= sheet.Rows.Count) return;

        if (args.ItemContainer.ContentTemplateRoot is not StackPanel rowPanel)
        {
            return;
        }

        bool lightCanvas = IsDocCanvasLight();
        var borderBrush = new SolidColorBrush(lightCanvas
            ? Color.FromArgb(255, 224, 224, 224)
            : Color.FromArgb(255, 52, 52, 52));
        var rowBg = new SolidColorBrush(lightCanvas
            ? (rowIndex % 2 == 0 ? Color.FromArgb(255, 255, 255, 255) : Color.FromArgb(255, 249, 249, 250))
            : (rowIndex % 2 == 0 ? Color.FromArgb(255, 30, 30, 30) : Color.FromArgb(255, 35, 35, 35)));
        var rowNumBg = new SolidColorBrush(lightCanvas
            ? Color.FromArgb(255, 243, 243, 243)
            : Color.FromArgb(255, 38, 38, 38));
        var cellInk = new SolidColorBrush(lightCanvas
            ? Color.FromArgb(255, 24, 24, 24)
            : Color.FromArgb(255, 240, 240, 240));
        var rowNumInk = new SolidColorBrush(lightCanvas
            ? Color.FromArgb(255, 96, 96, 96)
            : Color.FromArgb(255, 165, 165, 165));

        rowPanel.Background = rowBg;

        // Rebuild recycled row cells only when column count changes.
        if (rowPanel.Children.Count != sheet.ColumnCount + 1)
        {
            rowPanel.Children.Clear();
            rowPanel.Children.Add(CreateFixedDataCell(44, borderBrush, rowNumBg, rowNumInk, isRowNum: true));
            for (int c = 0; c < sheet.ColumnCount; c++)
            {
                int w = c < sheet.ColumnWidths.Length ? sheet.ColumnWidths[c] : 96;
                rowPanel.Children.Add(CreateFixedDataCell(w, borderBrush, null, cellInk, isRowNum: false));
            }
        }

        var rowArr = sheet.Rows[rowIndex];

        if (rowPanel.Children[0] is Border rowNumBorder)
        {
            rowNumBorder.BorderBrush = borderBrush;
            rowNumBorder.Background = rowNumBg;
            if (rowNumBorder.Child is TextBlock rowNumTb)
            {
                rowNumTb.Text = (rowIndex + 1).ToString();
                rowNumTb.Foreground = rowNumInk;
            }
        }

        for (int c = 0; c < sheet.ColumnCount; c++)
        {
            if (rowPanel.Children[c + 1] is Border cellBorder)
            {
                cellBorder.BorderBrush = borderBrush;
                string cellText = c < rowArr.Length ? rowArr[c] : string.Empty;
                if (cellBorder.Child is TextBlock tb)
                {
                    tb.Text = cellText;
                    tb.Foreground = cellInk;
                }
                ToolTipService.SetToolTip(cellBorder, cellText.Length > 24 ? cellText : null);
            }
        }

        args.Handled = true;
    }

    private static Border CreateFixedHeaderCell(string text, int width, Brush borderBrush, Brush bg, Brush fg) => new()
    {
        Width = width,
        Height = 28,
        BorderBrush = borderBrush,
        BorderThickness = new Thickness(0, 0, 1, 1),
        Background = bg,
        Padding = new Thickness(6, 0, 6, 0),
        Child = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = fg,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        },
    };

    private static Border CreateFixedDataCell(int width, Brush borderBrush, Brush? bg, Brush fg, bool isRowNum) => new()
    {
        Width = width,
        MinHeight = 28,
        BorderBrush = borderBrush,
        BorderThickness = new Thickness(0, 0, 1, 1),
        Background = bg,
        Padding = new Thickness(8, 4, 8, 4),
        Child = new TextBlock
        {
            FontSize = 12,
            Foreground = fg,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = isRowNum ? HorizontalAlignment.Center : HorizontalAlignment.Left,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 2,
            TextWrapping = TextWrapping.Wrap,
        },
    };

    private static string GetExcelColumnLabel(int zeroBasedCol)
    {
        string label = string.Empty;
        int n = zeroBasedCol + 1;
        while (n > 0)
        {
            int rem = (n - 1) % 26;
            label = (char)('A' + rem) + label;
            n = (n - 1) / 26;
        }
        return label;
    }

    private async Task RenderCurrentSlideAsync(string filePath, FileDetailsInfo details, CancellationToken ct)
    {
        if (_currentSlides is null || _currentSlides.Count == 0) return;

        int idx = Math.Clamp(_currentSlideIndex, 0, _currentSlides.Count - 1);
        _currentSlideIndex = idx;
        var slide = _currentSlides[idx];

        SlideTitleText.Text = slide.Title;
        SlidePageIndicator.Text = $"Slide {slide.SlideNumber} of {_currentSlides.Count}";
        SlidePrevButton.IsEnabled = idx > 0;
        SlideNextButton.IsEnabled = idx < _currentSlides.Count - 1;

        if (slide.BodyLines.Count > 0)
        {
            SlideBodyText.Text = string.Join("\n", slide.BodyLines);
            SlideBodyText.Visibility = Visibility.Visible;
        }
        else
        {
            SlideBodyText.Text = string.Empty;
            SlideBodyText.Visibility = Visibility.Collapsed;
        }

        // Apply slide background color if specified in the slide XML
        if (!string.IsNullOrWhiteSpace(slide.BackgroundHex)
            && slide.BackgroundHex.Length == 6
            && byte.TryParse(slide.BackgroundHex.AsSpan(0, 2), System.Globalization.NumberStyles.HexNumber, null, out byte r)
            && byte.TryParse(slide.BackgroundHex.AsSpan(2, 2), System.Globalization.NumberStyles.HexNumber, null, out byte g)
            && byte.TryParse(slide.BackgroundHex.AsSpan(4, 2), System.Globalization.NumberStyles.HexNumber, null, out byte b))
        {
            SlideCardBorder.Background = new SolidColorBrush(Color.FromArgb(255, r, g, b));
            double luminance = 0.299 * r + 0.587 * g + 0.114 * b;
            var ink = new SolidColorBrush(luminance < 135 ? Colors.White : Color.FromArgb(255, 24, 24, 24));
            var subInk = new SolidColorBrush(luminance < 135 ? Color.FromArgb(230, 235, 235, 235) : Color.FromArgb(220, 56, 56, 56));
            SlideTitleText.Foreground = ink;
            SlideBodyText.Foreground = subInk;
        }
        else
        {
            SlideCardBorder.ClearValue(Border.BackgroundProperty);
            SlideTitleText.ClearValue(TextBlock.ForegroundProperty);
            SlideBodyText.ClearValue(TextBlock.ForegroundProperty);
        }

        // Lazily decode up to 4 embedded images for the current slide, capped to viewport bounds.
        SlideImagesPanel.Children.Clear();
        SlideImagesPanel.Visibility = Visibility.Collapsed;

        if (slide.MediaEntryPaths.Count > 0)
        {
            var (maxW, maxH) = GetViewportPixelBounds();
            int imgCapW = Math.Min(maxW, _isEnergySaverActive ? 960 : 1280);
            int imgCapH = Math.Min(maxH, slide.MediaEntryPaths.Count > 1 ? (_isEnergySaverActive ? 320 : 420) : (_isEnergySaverActive ? 540 : 680));

            int loaded = 0;
            foreach (var mediaPath in slide.MediaEntryPaths.Take(4))
            {
                try
                {
                    var decoded = await OfficePreviewLoader.LoadEmbeddedMediaImageAsync(
                        filePath,
                        mediaPath,
                        imgCapW,
                        imgCapH,
                        ct);

                    if (!ct.IsCancellationRequested && decoded is { } img)
                    {
                        var imageControl = new Image
                        {
                            Source = FileDetailsService.CreateWriteableBitmapFromBgra(img.BgraPixels, img.Width, img.Height),
                            MaxHeight = slide.MediaEntryPaths.Count > 1 ? 260 : 380,
                            Stretch = Stretch.Uniform,
                            HorizontalAlignment = HorizontalAlignment.Center,
                        };
                        SlideImagesPanel.Children.Add(imageControl);
                        loaded++;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // Skip unsupported embedded vector/legacy formats (e.g. EMF/WMF).
                }
            }

            if (loaded > 0)
            {
                SlideImagesPanel.Visibility = Visibility.Visible;
            }
        }

        UpdateDetailsStrip(details, $"Slide {slide.SlideNumber} of {_currentSlides.Count}");
    }

    private async void NavigateSlideAsync(int delta)
    {
        if (_currentSlides is null || _currentSlides.Count == 0 || _currentDetails is null || string.IsNullOrEmpty(_currentFilePath))
        {
            return;
        }

        int next = Math.Clamp(_currentSlideIndex + delta, 0, _currentSlides.Count - 1);
        if (next == _currentSlideIndex) return;
        _currentSlideIndex = next;

        _auxCts?.Cancel();
        _auxCts?.Dispose();
        _auxCts = new CancellationTokenSource();
        try
        {
            await RenderCurrentSlideAsync(_currentFilePath, _currentDetails, _auxCts.Token);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task<bool> TryActivateShellPreviewHandlerAsync(string filePath, CancellationToken ct)
    {
        _shellPreviewHost ??= new ShellPreviewHandlerHost();

        // Guard against CloseOnFocusLost firing if EXCEL.EXE / POWERPNT.EXE briefly touches focus during DoPreview().
        _suppressFocusLostClose = true;
        try
        {
            bool attached = await _shellPreviewHost.TryAttachAsync(
                _hwnd,
                filePath,
                GetViewportScreenRect,
                _isPinned,
                _isDarkTheme,
                ct);

            if (attached)
            {
                ShowOnlyPanel(ShellPreviewFramePanel);
                AutoResizeToGenerousReadingSize();
                return true;
            }
            return false;
        }
        finally
        {
            _suppressFocusLostClose = false;
        }
    }

    private NativeMethods.RECT GetViewportScreenRect()
    {
        double scale = GetEffectiveDpiScale();

        // 13 DIP inset aligns cleanly inside ShellPreviewFramePanel's 12px padding + 1px card border.
        int inset = (int)Math.Round(13 * scale);
        int topOffset = (int)Math.Round(40 * scale) + inset;
        int bottomOffset = (int)Math.Round(28 * scale) + inset;
        int clientW = Math.Max(1, _appWindow.ClientSize.Width - inset * 2);
        int clientH = Math.Max(1, _appWindow.ClientSize.Height - topOffset - bottomOffset);

        var origin = new NativeMethods.POINT { X = inset, Y = topOffset };
        NativeMethods.ClientToScreen(_hwnd, ref origin);

        return new NativeMethods.RECT
        {
            Left = origin.X,
            Top = origin.Y,
            Right = origin.X + clientW,
            Bottom = origin.Y + clientH,
        };
    }

    private async Task LoadArchiveAsync(string filePath, FileDetailsInfo details, CancellationToken ct)
    {
        var data = await ArchivePreviewLoader.LoadAsync(filePath, ct);
        ct.ThrowIfCancellationRequested();

        ShowOnlyPanel(ArchivePanel);
        AutoResizeToFixedDip(760, 560);
        ArchiveListView.ItemsSource = data.Entries;

        string countStr = data.IsTruncated
            ? $"Showing {data.Entries.Count:N0} of {data.TotalEntryCount:N0} items"
            : $"{data.TotalEntryCount:N0} {(data.TotalEntryCount == 1 ? "item" : "items")}";
        string unpacked = data.TotalUncompressedBytes > 0
            ? $" · {ArchiveEntryInfo.FormatByteSize(data.TotalUncompressedBytes)} unpacked"
            : string.Empty;

        UpdateDetailsStrip(details, $"{countStr}{unpacked}");
    }

    private async Task LoadFontAsync(string filePath, FileDetailsInfo details, CancellationToken ct)
    {
        var data = await FontPreviewLoader.LoadAsync(filePath, ct);
        ct.ThrowIfCancellationRequested();

        ShowOnlyPanel(FontPanel);
        AutoResizeToFixedDip(800, 600);
        FontHeaderTitle.Text = $"{data.FamilyName} — {data.SubfamilyName}";

        var meta = new List<string> { data.FormatLabel };
        if (!string.IsNullOrWhiteSpace(data.Version)) meta.Add(data.Version);
        if (!string.IsNullOrWhiteSpace(data.Designer)) meta.Add(data.Designer);
        if (data.TableCount > 0) meta.Add($"{data.TableCount} tables");
        if (!string.IsNullOrWhiteSpace(data.Copyright)) meta.Add(data.Copyright);
        FontHeaderMeta.Text = string.Join(" · ", meta);

        if (!string.IsNullOrEmpty(data.RenderFontFamilyUri))
        {
            var ff = new FontFamily(data.RenderFontFamilyUri);
            FontSpecimenLarge.FontFamily = ff;
            FontSpecimenMedium.FontFamily = ff;
            FontSpecimenSmall.FontFamily = ff;
            FontSpecimenBody.FontFamily = ff;
            FontSpecimenStack.Visibility = Visibility.Visible;
            FontNoticeText.Visibility = Visibility.Collapsed;
        }
        else
        {
            FontSpecimenStack.Visibility = Visibility.Collapsed;
            FontNoticeText.Text = "Web font container previewed from header metadata (install or convert to TTF/OTF for DirectWrite specimen rendering).";
            FontNoticeText.Visibility = Visibility.Visible;
        }

        UpdateDetailsStrip(details, data.FormatLabel);
    }

    private async Task LoadSummaryAsync(string filePath, FileDetailsInfo details, CancellationToken ct, string? errorNote = null)
    {
        var largeIcon = await Task.Run(() => FileDetailsService.ExtractShellIconBgra(filePath, details.IsDirectory, largeIcon: true), ct);
        ct.ThrowIfCancellationRequested();

        ShowOnlyPanel(SummaryPanel);
        AutoResizeToFixedDip(540, 380);
        if (largeIcon is { } ic)
        {
            SummaryFileIcon.Source = FileDetailsService.CreateWriteableBitmapFromBgra(ic.Pixels, ic.Width, ic.Height);
        }

        SummaryFileName.Text = details.FileName;
        SummaryFileType.Text = string.IsNullOrEmpty(errorNote) ? details.FileType : $"{details.FileType} (Preview fallback)";
        SummarySizeText.Text = details.IsDirectory
            ? details.FormattedSize
            : $"{details.FormattedSize} ({details.SizeBytes:N0} bytes)";
        SummaryModifiedText.Text = FormatTimestamp(details.ModifiedAt);
        SummaryCreatedText.Text = FormatTimestamp(details.CreatedAt);
        SummaryAttributesText.Text = details.Attributes.ToString();

        if (details.IsDirectory)
        {
            SummaryHashLabel.Visibility = Visibility.Collapsed;
            SummaryHashText.Visibility = Visibility.Collapsed;
            ComputeHashButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            SummaryHashLabel.Visibility = Visibility.Visible;
            SummaryHashText.Visibility = Visibility.Visible;

            // Avoid reading large unknown binaries into RAM/SSD automatically;
            // auto-hash only small files (<= 16 MB) and offer a manual Compute button above that.
            if (details.SizeBytes <= 16 * 1024 * 1024)
            {
                ComputeHashButton.Visibility = Visibility.Collapsed;
                SummaryHashText.Text = "Computing...";
                _ = ComputeHashForSummaryAsync(filePath, ct);
            }
            else
            {
                SummaryHashText.Text = "File larger than 16 MB";
                ComputeHashButton.Visibility = Visibility.Visible;
            }
        }

        UpdateDetailsStrip(details, null);
    }

    private async Task ComputeHashForSummaryAsync(string filePath, CancellationToken ct)
    {
        try
        {
            string hash = await FileDetailsService.ComputeSha256Async(filePath, ct);
            if (!ct.IsCancellationRequested && string.Equals(_currentFilePath, filePath, StringComparison.OrdinalIgnoreCase))
            {
                SummaryHashText.Text = hash;
                ComputeHashButton.Visibility = Visibility.Collapsed;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            if (!ct.IsCancellationRequested)
            {
                SummaryHashText.Text = "Unavailable";
            }
        }
    }

    // ---- Resource Teardown & Helpers ----

    private void ReleaseAllPreviewResources()
    {
        _castFlyoutActiveHwnd = 0;
        _shellPreviewHost?.Unload();
        DisposeActiveMediaPlayer();

        _pdfSession?.Dispose();
        _pdfSession = null;
        _currentSlides = null;
        _currentSlideIndex = 0;
        _currentWordPages = null;
        _currentWordPageIndex = 0;
        _currentSheets = null;
        _currentSheetIndex = 0;
        _activeSpreadsheetSheet = null;

        PreviewImage.Source = null;
        PdfPageImage.Source = null;
        SlideImagesPanel.Children.Clear();
        WordPageContentStack.Children.Clear();
        SpreadsheetListView.ItemsSource = null;
        SpreadsheetHeaderRow.Children.Clear();
        SheetTabsPanel.Children.Clear();
        TitleFileIcon.Source = null;
        SummaryFileIcon.Source = null;
        AudioAlbumArt.Source = null;
        ArchiveListView.ItemsSource = null;
        TextPreviewBox.Text = string.Empty;
        OfficeContentBox.Text = string.Empty;

        ResetZoomAndScroll();
        HideAllPanels();
    }

    private void ResetZoomAndScroll()
    {
        PdfScrollViewer.ChangeView(0, 0, 1.0f, disableAnimation: true);
        WordPageScrollViewer.ChangeView(0, 0, 1.0f, disableAnimation: true);
    }

    private void DisposeActiveMediaPlayer()
    {
        if (_activeMediaElement is not null)
        {
            try { _activeMediaElement.SetMediaPlayer(null); } catch { }
            VideoPanel.Children.Clear();
            AudioPlayerHost.Children.Clear();
            _activeMediaElement = null;
        }

        if (_activeMediaPlayer is not null)
        {
            try
            {
                _activeMediaPlayer.Pause();
                _activeMediaPlayer.Source = null;
                _activeMediaPlayer.Dispose();
            }
            catch
            {
                // Ignore teardown race.
            }
            _activeMediaPlayer = null;
        }
    }

    private void CancelAllPendingLoads()
    {
        if (_loadCts is not null)
        {
            _loadCts.Cancel();
            _loadCts.Dispose();
            _loadCts = null;
        }

        if (_auxCts is not null)
        {
            _auxCts.Cancel();
            _auxCts.Dispose();
            _auxCts = null;
        }
    }

    private void HideAllPanels()
    {
        ImagePanel.Visibility = Visibility.Collapsed;
        VideoPanel.Visibility = Visibility.Collapsed;
        AudioPanel.Visibility = Visibility.Collapsed;
        PdfPanel.Visibility = Visibility.Collapsed;
        TextPanel.Visibility = Visibility.Collapsed;
        ShellPreviewFramePanel.Visibility = Visibility.Collapsed;
        WordDocumentPanel.Visibility = Visibility.Collapsed;
        SlideDeckPanel.Visibility = Visibility.Collapsed;
        SpreadsheetPanel.Visibility = Visibility.Collapsed;
        OfficePanel.Visibility = Visibility.Collapsed;
        ArchivePanel.Visibility = Visibility.Collapsed;
        FontPanel.Visibility = Visibility.Collapsed;
        SummaryPanel.Visibility = Visibility.Collapsed;
    }

    private void ShowOnlyPanel(UIElement panel)
    {
        HideAllPanels();
        panel.Visibility = Visibility.Visible;
    }

    private void UpdateDetailsStrip(FileDetailsInfo details, string? extraMetric)
    {
        var left = new List<string> { details.FileType, details.FormattedSize };
        if (details.ModifiedAt > DateTimeOffset.MinValue)
        {
            left.Add($"Modified {details.ModifiedAt.ToLocalTime():yyyy-MM-dd HH:mm}");
        }
        DetailsLeftText.Text = string.Join("  ·  ", left);
        DetailsRightText.Text = extraMetric ?? string.Empty;
    }

    private static string FormatDuration(TimeSpan duration) =>
        duration.TotalHours >= 1
            ? duration.ToString(@"h\:mm\:ss")
            : duration.ToString(@"mm\:ss");

    private static string FormatTimestamp(DateTimeOffset dto) =>
        dto > DateTimeOffset.MinValue ? dto.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") : "—";

    // ---- CommandBar & UI Events ----

    private void TitleDragArea_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(TitleDragArea).Properties.IsLeftButtonPressed)
        {
            return;
        }

        NativeMethods.GetCursorPos(out _dragStartCursor);
        _dragStartWindowPos = _appWindow.Position;
        _isDraggingWindow = true;
        TitleDragArea.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void TitleDragArea_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingWindow) return;

        // Safety guard: end drag immediately if left mouse button is no longer held.
        if ((NativeMethods.GetAsyncKeyState(0x01 /* VK_LBUTTON */) & 0x8000) == 0)
        {
            EndWindowDrag(e.Pointer);
            return;
        }

        NativeMethods.GetCursorPos(out var currentCursor);
        int newX = _dragStartWindowPos.X + (currentCursor.X - _dragStartCursor.X);
        int newY = _dragStartWindowPos.Y + (currentCursor.Y - _dragStartCursor.Y);
        _appWindow.Move(new PointInt32(newX, newY));
        e.Handled = true;
    }

    private void TitleDragArea_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_isDraggingWindow)
        {
            EndWindowDrag(e.Pointer);
            e.Handled = true;
        }
    }

    private void TitleDragArea_PointerCanceled(object sender, PointerRoutedEventArgs e) => EndWindowDrag(e.Pointer);

    private void TitleDragArea_PointerCaptureLost(object sender, PointerRoutedEventArgs e) => _isDraggingWindow = false;

    private void EndWindowDrag(Microsoft.UI.Xaml.Input.Pointer pointer)
    {
        _isDraggingWindow = false;
        TitleDragArea.ReleasePointerCapture(pointer);
    }

    private void OpenWithButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_currentFilePath) || Directory.Exists(_currentFilePath)) return;

        _suppressFocusLostClose = true;
        try
        {
            var info = new NativeMethods.OPENASINFO
            {
                pcszFile = _currentFilePath,
                pcszClass = null,
                oaifInFlags = NativeMethods.OAIF_ALLOW_REGISTRATION | NativeMethods.OAIF_EXEC,
            };
            NativeMethods.SHOpenWithDialog(_hwnd, ref info);
        }
        finally
        {
            _suppressFocusLostClose = false;
        }
    }

    private void OpenDefaultButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_currentFilePath)) return;
        try
        {
            Process.Start(new ProcessStartInfo(_currentFilePath) { UseShellExecute = true });
            if (!_isPinned)
            {
                ClosePreview();
            }
        }
        catch
        {
            // Ignore shell launch failures.
        }
    }

    private async void ShareButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_currentFilePath) || Directory.Exists(_currentFilePath)) return;

        _suppressFocusLostClose = true;
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(_currentFilePath);
            var interop = DataTransferManager.As<IDataTransferManagerInterop>();
            Guid dtmIid = new("A5CAEE9B-8708-49D1-8D36-67D25A8DA00C");
            if (interop.GetForWindow(_hwnd, dtmIid, out nint dtmPtr) != 0 || dtmPtr == 0)
            {
                return;
            }

            try
            {
                var dtm = WinRT.MarshalInterface<DataTransferManager>.FromAbi(dtmPtr);
                void OnDataRequested(DataTransferManager s, DataRequestedEventArgs args)
                {
                    s.DataRequested -= OnDataRequested;
                    args.Request.Data.Properties.Title = file.Name;
                    args.Request.Data.SetStorageItems(new IStorageItem[] { file });
                }

                dtm.DataRequested += OnDataRequested;
                interop.ShowShareUIForWindow(_hwnd);
                await Task.Delay(400);
            }
            finally
            {
                Marshal.Release(dtmPtr);
            }
        }
        catch
        {
            // Share UI unavailable on certain system configurations.
        }
        finally
        {
            _suppressFocusLostClose = false;
        }
    }

    private void PinButton_Click(object sender, RoutedEventArgs e)
    {
        SetAlwaysOnTop(PinButton.IsChecked == true, raiseEvent: true);
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => ClosePreview();

    private void PdfPrevButton_Click(object sender, RoutedEventArgs e) => NavigatePdfPageAsync(-1);

    private void PdfNextButton_Click(object sender, RoutedEventArgs e) => NavigatePdfPageAsync(1);

    private void WordPrevButton_Click(object sender, RoutedEventArgs e) => NavigateWordPageAsync(-1);

    private void WordNextButton_Click(object sender, RoutedEventArgs e) => NavigateWordPageAsync(1);

    private void SlidePrevButton_Click(object sender, RoutedEventArgs e) => NavigateSlideAsync(-1);

    private void SlideNextButton_Click(object sender, RoutedEventArgs e) => NavigateSlideAsync(1);

    private void SlideDeckPanel_ManipulationCompleted(object sender, ManipulationCompletedRoutedEventArgs e)
    {
        if (_currentSlides is null || _currentSlides.Count <= 1) return;

        double dy = e.Cumulative.Translation.Y;
        double dx = e.Cumulative.Translation.X;

        // Vertical touch swipe: swipe up = next slide, swipe down = previous slide (strictly clamped, no wrap).
        if (Math.Abs(dy) >= 40 && Math.Abs(dy) > Math.Abs(dx))
        {
            if (dy < 0 && _currentSlideIndex < _currentSlides.Count - 1)
            {
                NavigateSlideAsync(1);
            }
            else if (dy > 0 && _currentSlideIndex > 0)
            {
                NavigateSlideAsync(-1);
            }
            e.Handled = true;
        }
    }

    private void SlideDeckPanel_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_currentSlides is null || _currentSlides.Count <= 1) return;

        int delta = e.GetCurrentPoint(SlideDeckPanel).Properties.MouseWheelDelta;
        if (delta > 0)
        {
            // Stop cleanly at Slide 1 (no wrap-around).
            if (_currentSlideIndex > 0)
            {
                NavigateSlideAsync(-1);
            }
            e.Handled = true;
        }
        else if (delta < 0)
        {
            // Stop cleanly at the last slide (no wrap-around).
            if (_currentSlideIndex < _currentSlides.Count - 1)
            {
                NavigateSlideAsync(1);
            }
            e.Handled = true;
        }
    }

    private async void LoadRestTextButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_currentFilePath) || _currentDetails is null) return;
        LoadRestTextButton.IsEnabled = false;

        _auxCts?.Cancel();
        _auxCts?.Dispose();
        _auxCts = new CancellationTokenSource();
        var ct = _auxCts.Token;

        try
        {
            var full = await TextPreviewLoader.LoadFullAsync(_currentFilePath, ct);
            if (!ct.IsCancellationRequested && _currentDetails is not null)
            {
                ApplyTextData(full, _currentDetails);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            LoadRestTextButton.IsEnabled = true;
        }
    }

    private async void UseShellPreviewButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_currentFilePath) || _currentDetails is null) return;
        if (await TryActivateShellPreviewHandlerAsync(_currentFilePath, CancellationToken.None))
        {
            UpdateDetailsStrip(_currentDetails, "Native Office Preview");
        }
    }

    private void ComputeHashButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_currentFilePath)) return;
        ComputeHashButton.Visibility = Visibility.Collapsed;
        SummaryHashText.Text = "Computing...";

        _auxCts?.Cancel();
        _auxCts?.Dispose();
        _auxCts = new CancellationTokenSource();
        _ = ComputeHashForSummaryAsync(_currentFilePath, _auxCts.Token);
    }

    private void ViewportHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_shellPreviewHost is { IsActive: true })
        {
            _shellPreviewHost.UpdateBounds(GetViewportScreenRect(), _isPinned);
        }
    }

    private void RootGrid_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (PdfPanel.Visibility == Visibility.Visible)
        {
            if (e.Key == VirtualKey.PageUp)
            {
                NavigatePdfPageAsync(-1);
                e.Handled = true;
            }
            else if (e.Key == VirtualKey.PageDown)
            {
                NavigatePdfPageAsync(1);
                e.Handled = true;
            }
        }
        else if (WordDocumentPanel.Visibility == Visibility.Visible)
        {
            if (e.Key == VirtualKey.PageUp)
            {
                NavigateWordPageAsync(-1);
                e.Handled = true;
            }
            else if (e.Key == VirtualKey.PageDown)
            {
                NavigateWordPageAsync(1);
                e.Handled = true;
            }
        }
        else if (SlideDeckPanel.Visibility == Visibility.Visible)
        {
            if (e.Key == VirtualKey.PageUp)
            {
                NavigateSlideAsync(-1);
                e.Handled = true;
            }
            else if (e.Key == VirtualKey.PageDown)
            {
                NavigateSlideAsync(1);
                e.Handled = true;
            }
        }
    }
}
