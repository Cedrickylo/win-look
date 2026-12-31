using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Win32;
using Windows.Graphics;
using Windows.System;
using Windows.UI;
using Windows.UI.ViewManagement;
using WinLook.Interop;
using WinLook.Ipc;
using WinLook.Logging;
using WinLook.Services;
using WinRT.Interop;

namespace WinLook.Views;

/// <summary>
/// Native Windows 11 WinUI 3 About WinLook window with Mica Alt backdrop,
/// dark/light theme sync, tray-relative positioning, version/edition info, and quick links.
/// </summary>
public sealed partial class AboutWindow : Window
{
    private const int DefaultDipWidth = 480;
    private const int DefaultDipHeight = 436;
    private const int TrayAnchorMarginDip = 12;

    private const string GitHubRepoUrl = "https://github.com/Cedrickylo/win-look";
    private const string GitHubReleasesUrl = "https://github.com/Cedrickylo/win-look/releases";
    private const string GitHubIssuesUrl = "https://github.com/Cedrickylo/win-look/issues";

    private readonly UISettings _uiSettings = new();
    private readonly AccessibilitySettings _accessibilitySettings = new();
    private readonly nint _hwnd;
    private readonly AppWindow _appWindow;
    private readonly OverlappedPresenter _presenter;

    private bool _isEnergySaverActive;
    private bool _isVisible;
    private bool _isClosing;
    private bool _allowRealClose;

    public event EventHandler? OpenUpdatesRequested;
    public event EventHandler? WindowDismissed;

    public AboutWindow(bool initialEnergySaverActive)
    {
        InitializeComponent();

        _hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(_hwnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);
        _presenter = (OverlappedPresenter)_appWindow.Presenter;
        _isEnergySaverActive = initialEnergySaverActive;

        ConfigureWindowChrome();
        ApplyAppIcon();
        ApplySystemVisualSettings();

        _uiSettings.ColorValuesChanged += OnUiSettingsChanged;
        _uiSettings.AdvancedEffectsEnabledChanged += OnUiSettingsChanged;
        _appWindow.Closing += OnAppWindowClosing;
        Closed += OnWindowClosed;
    }

    public void ShowPayload(AboutWindowPayload payload)
    {
        VersionBadgeText.Text = $"v{payload.AppVersion}";
        EditionBadgeText.Text = payload.IsPortableMode ? "Portable" : "Installed";
        VersionDetailText.Text = $"{payload.AppVersion} ({payload.Architecture}) · {(payload.IsPortableMode ? "Portable edition" : "Standard installer")}";

        PositionRelativeToTrayAnchor(payload.AnchorX, payload.AnchorY);

        _isVisible = true;
        ApplySystemVisualSettings();
        if (_presenter.State == OverlappedPresenterState.Minimized)
        {
            _presenter.Restore();
        }
        _appWindow.MoveInZOrderAtTop();
        _appWindow.Show(true);
        Activate();
        ForceActivateWindow(_hwnd);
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
        });
    }

    public void ForceDestroy()
    {
        _allowRealClose = true;
        try { Close(); } catch { }
    }

    private void DismissWindow()
    {
        if (_isClosing || !_isVisible) return;
        _isVisible = false;
        SystemBackdrop = null;
        _appWindow.Hide();
        WindowDismissed?.Invoke(this, EventArgs.Empty);
    }

    private void CheckUpdatesButton_Click(object sender, RoutedEventArgs e)
    {
        OpenUpdatesRequested?.Invoke(this, EventArgs.Empty);
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        DismissWindow();
    }

    private void GitHubLink_Click(object sender, RoutedEventArgs e) => OpenExternalUrl(GitHubRepoUrl);
    private void ReleasesLink_Click(object sender, RoutedEventArgs e) => OpenExternalUrl(GitHubReleasesUrl);
    private void IssuesLink_Click(object sender, RoutedEventArgs e) => OpenExternalUrl(GitHubIssuesUrl);

    private static void OpenExternalUrl(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            _ = Launcher.LaunchUriAsync(uri);
        }
    }

    private unsafe void ConfigureWindowChrome()
    {
        try
        {
            ExtendsContentIntoTitleBar = true;
            if (AppWindowTitleBar.IsCustomizationSupported())
            {
                _appWindow.TitleBar.ExtendsContentIntoTitleBar = true;
            }
            SetTitleBar(AppTitleBar);
        }
        catch (Exception ex)
        {
            CrashLogger.Log("AboutWindow.ConfigureChrome", ex);
        }

        _presenter.IsMinimizable = false;
        _presenter.IsMaximizable = false;
        _presenter.IsResizable = false;

        int cornerPref = NativeMethods.DWMWCP_ROUND;
        NativeMethods.DwmSetWindowAttribute(_hwnd, NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE, &cornerPref, sizeof(int));

        uint defaultBorder = NativeMethods.DWMWA_COLOR_DEFAULT;
        NativeMethods.DwmSetWindowAttribute(_hwnd, NativeMethods.DWMWA_BORDER_COLOR, &defaultBorder, sizeof(uint));
    }

    private void ApplyAppIcon()
    {
        try
        {
            string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "WinLook.ico");
            if (File.Exists(iconPath))
            {
                _appWindow.SetIcon(iconPath);
                var bmp = new BitmapImage(new Uri(iconPath));
                TitleBarIcon.Source = bmp;
                AppHeroIcon.Source = bmp;
            }
        }
        catch
        {
            // Ignore if icon asset is unavailable.
        }
    }

    private void PositionRelativeToTrayAnchor(int? anchorX, int? anchorY)
    {
        nint hMon = anchorX.HasValue && anchorY.HasValue
            ? NativeMethods.MonitorFromPoint(new NativeMethods.POINT { X = anchorX.Value, Y = anchorY.Value }, NativeMethods.MONITOR_DEFAULTTONEAREST)
            : NativeMethods.MonitorFromWindow(_hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);

        double scale = GetEffectiveDpiScale(hMon);
        int width = (int)Math.Round(DefaultDipWidth * scale);
        int height = (int)Math.Round(DefaultDipHeight * scale);
        int margin = (int)Math.Round(TrayAnchorMarginDip * scale);

        var mi = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (NativeMethods.GetMonitorInfoW(hMon, ref mi))
        {
            var mon = mi.rcMonitor;
            var work = mi.rcWork;
            width = Math.Min(width, Math.Max(360, work.Width - (margin * 2)));
            height = Math.Min(height, Math.Max(320, work.Height - (margin * 2)));

            int minX = work.Left + margin;
            int maxX = Math.Max(minX, work.Right - width - margin);
            int minY = work.Top + margin;
            int maxY = Math.Max(minY, work.Bottom - height - margin);

            int x;
            int y;

            bool taskbarTop = work.Top > mon.Top;
            bool taskbarLeft = work.Left > mon.Left;
            bool taskbarRight = work.Right < mon.Right;

            if (taskbarTop)
            {
                x = anchorX.HasValue ? anchorX.Value - (width / 2) : maxX;
                y = minY;
            }
            else if (taskbarLeft)
            {
                x = minX;
                y = anchorY.HasValue ? anchorY.Value - (height / 2) : maxY;
            }
            else if (taskbarRight)
            {
                x = maxX;
                y = anchorY.HasValue ? anchorY.Value - (height / 2) : maxY;
            }
            else
            {
                x = anchorX.HasValue ? anchorX.Value - (width / 2) : maxX;
                y = maxY;
            }

            x = Math.Clamp(x, minX, maxX);
            y = Math.Clamp(y, minY, maxY);

            _appWindow.MoveAndResize(new RectInt32(x, y, width, height));
        }
        else
        {
            _appWindow.Resize(new SizeInt32(width, height));
        }
    }

    private double GetEffectiveDpiScale(nint hMonitor)
    {
        if (hMonitor != 0
            && NativeMethods.GetDpiForMonitor(hMonitor, NativeMethods.MDT_EFFECTIVE_DPI, out uint monDpiX, out _) == 0
            && monDpiX >= 96)
        {
            return monDpiX / 96.0;
        }

        uint dpi = NativeMethods.GetDpiForWindow(_hwnd);
        return dpi >= 96 ? dpi / 96.0 : 1.0;
    }

    private static void ForceActivateWindow(nint hwnd)
    {
        NativeMethods.ShowWindow(hwnd, NativeMethods.SW_SHOW);
        NativeMethods.BringWindowToTop(hwnd);
        if (NativeMethods.SetForegroundWindow(hwnd) && NativeMethods.GetForegroundWindow() == hwnd)
        {
            return;
        }

        nint fgHwnd = NativeMethods.GetForegroundWindow();
        if (fgHwnd == 0 || fgHwnd == hwnd) return;

        uint fgThread = NativeMethods.GetWindowThreadProcessId(fgHwnd, out _);
        uint curThread = NativeMethods.GetCurrentThreadId();
        bool attached = fgThread != 0 && fgThread != curThread && NativeMethods.AttachThreadInput(curThread, fgThread, true);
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
                NativeMethods.AttachThreadInput(curThread, fgThread, false);
            }
        }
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

    private unsafe void ApplySystemVisualSettings()
    {
        if (_isClosing) return;

        bool isDark = ReadWindowsIsDarkAppMode();
        RootGrid.RequestedTheme = isDark ? ElementTheme.Dark : ElementTheme.Light;

        int useDarkImmersive = isDark ? 1 : 0;
        NativeMethods.DwmSetWindowAttribute(_hwnd, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, &useDarkImmersive, sizeof(int));

        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            var titleBar = _appWindow.TitleBar;
            titleBar.ButtonBackgroundColor = Colors.Transparent;
            titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
            titleBar.ButtonForegroundColor = isDark ? Color.FromArgb(255, 240, 240, 240) : Color.FromArgb(255, 28, 28, 28);
            titleBar.ButtonInactiveForegroundColor = isDark ? Color.FromArgb(255, 160, 160, 160) : Color.FromArgb(255, 110, 110, 110);
            titleBar.ButtonHoverForegroundColor = isDark ? Colors.White : Colors.Black;
            titleBar.ButtonHoverBackgroundColor = isDark ? Color.FromArgb(24, 255, 255, 255) : Color.FromArgb(16, 0, 0, 0);
            titleBar.ButtonPressedForegroundColor = isDark ? Color.FromArgb(255, 215, 215, 215) : Color.FromArgb(255, 50, 50, 50);
            titleBar.ButtonPressedBackgroundColor = isDark ? Color.FromArgb(16, 255, 255, 255) : Color.FromArgb(24, 0, 0, 0);
        }

        if (IsHighContrastEnabled())
        {
            SystemBackdrop = null;
            SolidFallbackLayer.Opacity = 0;
            SolidFallbackLayer.Background = null;
            RootGrid.Background = null;
            return;
        }

        RootGrid.Background = new SolidColorBrush(Colors.Transparent);
        SolidFallbackLayer.Background = new SolidColorBrush(isDark
            ? Color.FromArgb(255, 32, 32, 32)
            : Color.FromArgb(255, 243, 243, 243));

        bool useMicaAlt = _isVisible && ReadWindowsTransparencyEnabled() && MicaController.IsSupported();
        if (useMicaAlt)
        {
            if (SystemBackdrop is not MicaBackdrop mica || mica.Kind != MicaKind.BaseAlt)
            {
                SystemBackdrop = new MicaBackdrop { Kind = MicaKind.BaseAlt };
            }
            SolidFallbackLayer.Opacity = 0;
        }
        else
        {
            SystemBackdrop = null;
            SolidFallbackLayer.Opacity = 1;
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
        catch { }

        Color bg = _uiSettings.GetColorValue(UIColorType.Background);
        return bg.R < 128;
    }

    private bool ReadWindowsTransparencyEnabled()
    {
        if (_isEnergySaverActive || ResourceOptimizer.IsEnergySaverMode) return false;

        bool regTransparency = true;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", writable: false);
            if (key?.GetValue("EnableTransparency") is int enableTransparency)
            {
                regTransparency = enableTransparency != 0;
            }
        }
        catch { }

        return regTransparency && _uiSettings.AdvancedEffectsEnabled;
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowRealClose) return;
        args.Cancel = true;
        DismissWindow();
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        if (_isClosing) return;
        _isClosing = true;
        _isVisible = false;

        _appWindow.Closing -= OnAppWindowClosing;
        _uiSettings.ColorValuesChanged -= OnUiSettingsChanged;
        _uiSettings.AdvancedEffectsEnabledChanged -= OnUiSettingsChanged;
        WindowDismissed?.Invoke(this, EventArgs.Empty);
    }
}
