using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Win32;
using Windows.Graphics;
using Windows.System;
using Windows.UI;
using Windows.UI.ViewManagement;
using WinLook.Interop;
using WinLook.Logging;
using WinLook.Models;
using WinLook.Services;
using WinRT.Interop;

namespace WinLook.Views;

/// <summary>
/// Native Windows 11 WinUI 3 Updates &amp; Release Notes window with Mica Alt backdrop,
/// tray-relative positioning, dark/light theme sync, formatted GitHub release notes,
/// update settings, and auto-update progress.
/// </summary>
public sealed partial class UpdateWindow : Window
{
    private const int DefaultDipWidth = 540;
    private const int DefaultDipHeight = 600;
    private const int ExpandedWithNotesDipHeight = 696;
    private const int CompactSettingsDipHeight = 468;
    private const int CompactCollapsedDipHeight = 250;
    private const int MinDipWidth = 480;
    private const int MinDipHeight = 380;
    private const int TrayAnchorMarginDip = 12;
    private const string DefaultReleasesUrl = "https://github.com/Cedrickylo/win-look/releases";

    private readonly UISettings _uiSettings = new();
    private readonly AccessibilitySettings _accessibilitySettings = new();
    private readonly nint _hwnd;
    private readonly AppWindow _appWindow;
    private readonly OverlappedPresenter _presenter;

    private UpdateWindowPayload? _currentPayload;
    private string? _renderedReleaseNotesTag;
    private bool _suppressSettingsEvents;
    private bool _isEnergySaverActive;
    private bool _isVisible;
    private bool _isClosing;
    private bool _allowRealClose;
    private bool _hasPositioned;
    private int _lastDesiredDipHeight;

    public event EventHandler? CheckRequested;
    public event EventHandler? StartDownloadRequested;
    public event EventHandler? CancelDownloadRequested;
    public event EventHandler<string>? SkipVersionRequested;
    public event EventHandler<UpdateSettings>? SettingsChanged;
    public event EventHandler? WindowDismissed;

    public UpdateWindow(bool initialEnergySaverActive)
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

    public void ForceDestroy()
    {
        _allowRealClose = true;
        try { Close(); } catch { }
    }

    public void ApplyPayload(UpdateWindowPayload payload, bool bringToFront = false)
    {
        _currentPayload = payload;

        ApplySettingsToControls(payload.Settings);
        if (payload.FocusSettings)
        {
            SettingsExpander.IsExpanded = true;
        }
        else if (bringToFront && payload.Release is not null)
        {
            SettingsExpander.IsExpanded = false;
        }

        UpdateVisualState(payload);

        int desiredDipHeight = ComputeDesiredDipHeight(
            payload.Release is not null,
            SettingsExpander.IsExpanded,
            StatusInfoBar.IsOpen,
            ProgressCard.Visibility == Visibility.Visible);
        if (bringToFront || !_hasPositioned || _lastDesiredDipHeight != desiredDipHeight)
        {
            _lastDesiredDipHeight = desiredDipHeight;
            _hasPositioned = true;
            PositionRelativeToTrayAnchor(payload.AnchorX, payload.AnchorY, desiredDipHeight);
        }

        if (bringToFront)
        {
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

    private void UpdateVisualState(UpdateWindowPayload payload)
    {
        var state = payload.State;
        var release = payload.Release;
        var progress = payload.Progress;

        bool isDownloadingOrInstalling = state is UpdateCheckState.Downloading or UpdateCheckState.Verifying or UpdateCheckState.Installing;
        bool isUpdateReady = release is { IsUpdateAvailable: true };

        // Header icon, title, subtitle & package badge
        switch (state)
        {
            case UpdateCheckState.Checking:
                HeaderStatusIcon.Glyph = "\uE895";
                HeadlineText.Text = "Checking for Updates...";
                SubheadlineText.Text = "Contacting GitHub Releases (Cedrickylo/win-look)";
                PackageBadge.Visibility = Visibility.Collapsed;
                break;

            case UpdateCheckState.UpdateAvailable when release is not null:
                HeaderStatusIcon.Glyph = "\uE896";
                HeadlineText.Text = $"WinLook v{release.LatestVersion} is Available";
                SubheadlineText.Text = $"Current version: v{release.CurrentVersion}";
                ShowPackageBadge(release);
                break;

            case UpdateCheckState.Downloading when release is not null:
                HeaderStatusIcon.Glyph = "\uE896";
                HeadlineText.Text = $"Downloading WinLook v{release.LatestVersion}...";
                SubheadlineText.Text = $"Upgrading from v{release.CurrentVersion}";
                ShowPackageBadge(release);
                break;

            case UpdateCheckState.Verifying when release is not null:
                HeaderStatusIcon.Glyph = "\uEA18";
                HeadlineText.Text = $"Verifying WinLook v{release.LatestVersion}...";
                SubheadlineText.Text = "Checking SHA-256 integrity before installation";
                ShowPackageBadge(release);
                break;

            case UpdateCheckState.Installing when release is not null:
                HeaderStatusIcon.Glyph = "\uE777";
                HeadlineText.Text = $"Installing WinLook v{release.LatestVersion}...";
                SubheadlineText.Text = "WinLook will close and restart automatically";
                ShowPackageBadge(release);
                break;

            case UpdateCheckState.UpToDate:
                HeaderStatusIcon.Glyph = "\uE73E";
                HeadlineText.Text = "WinLook is Up to Date";
                SubheadlineText.Text = release is not null
                    ? $"You are running the latest release (v{release.CurrentVersion})"
                    : progress?.StatusMessage ?? "No newer release is available.";
                PackageBadge.Visibility = Visibility.Collapsed;
                break;

            case UpdateCheckState.Offline:
                HeaderStatusIcon.Glyph = "\uF384";
                HeadlineText.Text = "You're Offline";
                SubheadlineText.Text = "Connect to the internet to check for updates.";
                PackageBadge.Visibility = Visibility.Collapsed;
                break;

            case UpdateCheckState.Error:
                HeaderStatusIcon.Glyph = "\uE783";
                HeadlineText.Text = "Update Check Failed";
                SubheadlineText.Text = "You can retry or download the release from GitHub.";
                PackageBadge.Visibility = Visibility.Collapsed;
                break;

            default:
                HeaderStatusIcon.Glyph = "\uE895";
                HeadlineText.Text = "WinLook Updates";
                SubheadlineText.Text = "Check GitHub Releases for new versions.";
                PackageBadge.Visibility = Visibility.Collapsed;
                break;
        }

        // InfoBar for Offline / Error / UpToDate messages
        if (state == UpdateCheckState.Offline)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Warning;
            StatusInfoBar.Title = "No Internet Connection";
            StatusInfoBar.Message = progress?.StatusMessage ?? "WinLook skips background checks when offline so it never errors.";
            StatusInfoBar.Visibility = Visibility.Visible;
            StatusInfoBar.IsOpen = true;
        }
        else if (state == UpdateCheckState.Error)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Title = "Could Not Complete Update";
            StatusInfoBar.Message = progress?.ErrorDetail ?? progress?.StatusMessage ?? "An unexpected error occurred.";
            StatusInfoBar.Visibility = Visibility.Visible;
            StatusInfoBar.IsOpen = true;
        }
        else if (state == UpdateCheckState.UpToDate)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Success;
            StatusInfoBar.Title = "Up to Date";
            StatusInfoBar.Message = progress?.StatusMessage ?? "You have the latest version of WinLook.";
            StatusInfoBar.Visibility = Visibility.Visible;
            StatusInfoBar.IsOpen = true;
        }
        else
        {
            StatusInfoBar.IsOpen = false;
            StatusInfoBar.Visibility = Visibility.Collapsed;
        }

        // Progress card
        if (state == UpdateCheckState.Checking)
        {
            ProgressCard.Visibility = Visibility.Visible;
            ProgressStatusText.Text = progress?.StatusMessage ?? "Checking GitHub Releases...";
            ProgressPercentText.Text = string.Empty;
            DownloadProgressBar.IsIndeterminate = true;
        }
        else if (isDownloadingOrInstalling)
        {
            ProgressCard.Visibility = Visibility.Visible;
            ProgressStatusText.Text = progress?.StatusMessage ?? "Working...";
            bool indeterminate = state is UpdateCheckState.Verifying or UpdateCheckState.Installing
                || (progress is not null && progress.TotalBytes <= 0);
            DownloadProgressBar.IsIndeterminate = indeterminate;
            if (!indeterminate && progress is not null)
            {
                DownloadProgressBar.Value = Math.Clamp(progress.ProgressPercent, 0, 100);
                ProgressPercentText.Text = $"{Math.Round(progress.ProgressPercent):0}%";
            }
            else
            {
                ProgressPercentText.Text = string.Empty;
            }
        }
        else
        {
            ProgressCard.Visibility = Visibility.Collapsed;
        }

        // Release notes content
        if (release is not null)
        {
            ReleaseNotesRow.Height = new GridLength(1, GridUnitType.Star);
            ReleaseNotesCard.Visibility = Visibility.Visible;
            ReleaseNotesHeaderText.Text = release.IsUpdateAvailable
                ? $"What's New in {release.TagName}"
                : $"Current Release Notes ({release.TagName})";
            ReleaseDateText.Text = release.PublishedAtUtc.ToLocalTime().ToString("MMM d, yyyy", CultureInfo.CurrentCulture);

            string cacheKey = $"{release.TagName}|{release.ReleaseNotesMarkdown.Length}";
            if (!string.Equals(_renderedReleaseNotesTag, cacheKey, StringComparison.Ordinal))
            {
                _renderedReleaseNotesTag = cacheKey;
                MarkdownReleaseNotesRenderer.RenderInto(ReleaseNotesPanel, release.ReleaseNotesMarkdown);
            }
        }
        else
        {
            ReleaseNotesRow.Height = GridLength.Auto;
            ReleaseNotesCard.Visibility = Visibility.Collapsed;
        }

        // Footer buttons
        SkipVersionButton.Visibility = isUpdateReady && !isDownloadingOrInstalling
            ? Visibility.Visible
            : Visibility.Collapsed;

        SettingsCheckNowButton.IsEnabled = state != UpdateCheckState.Checking && !isDownloadingOrInstalling;

        if (state == UpdateCheckState.Downloading)
        {
            PrimaryActionButton.IsEnabled = false;
            PrimaryActionButton.Content = "Downloading...";
            SecondaryButton.Content = "Cancel";
            SecondaryButton.IsEnabled = true;
        }
        else if (state is UpdateCheckState.Verifying or UpdateCheckState.Installing)
        {
            PrimaryActionButton.IsEnabled = false;
            PrimaryActionButton.Content = state == UpdateCheckState.Verifying ? "Verifying..." : "Installing...";
            SecondaryButton.Content = "Cancel";
            SecondaryButton.IsEnabled = false;
        }
        else if (state == UpdateCheckState.Checking)
        {
            PrimaryActionButton.IsEnabled = false;
            PrimaryActionButton.Content = "Checking...";
            SecondaryButton.Content = "Close";
            SecondaryButton.IsEnabled = true;
        }
        else if (isUpdateReady && !string.IsNullOrWhiteSpace(release?.AssetDownloadUrl))
        {
            PrimaryActionButton.IsEnabled = true;
            PrimaryActionButton.Content = "Download & Update";
            SecondaryButton.Content = "Later";
            ToolTipService.SetToolTip(SecondaryButton, "Close for now — reopen anytime from 'Update Available' in the tray menu");
            SecondaryButton.IsEnabled = true;
        }
        else if (isUpdateReady)
        {
            PrimaryActionButton.IsEnabled = true;
            PrimaryActionButton.Content = "Open Release";
            SecondaryButton.Content = "Later";
            ToolTipService.SetToolTip(SecondaryButton, "Close for now — reopen anytime from 'Update Available' in the tray menu");
            SecondaryButton.IsEnabled = true;
        }
        else
        {
            PrimaryActionButton.IsEnabled = true;
            PrimaryActionButton.Content = state is UpdateCheckState.Offline or UpdateCheckState.Error ? "Retry" : "Check Now";
            SecondaryButton.Content = "Close";
            ToolTipService.SetToolTip(SecondaryButton, null);
            SecondaryButton.IsEnabled = true;
        }
    }

    private void ShowPackageBadge(UpdateReleaseInfo release)
    {
        string kind = release.IsPortableMode ? "Portable" : "Installer";
        string size = release.AssetSizeBytes > 0 ? $"{release.AssetSizeBytes / (1024.0 * 1024.0):0.1} MB · " : string.Empty;
        PackageBadgeText.Text = $"{size}{kind}";
        PackageBadge.Visibility = Visibility.Visible;
    }

    private void ApplySettingsToControls(UpdateSettings settings)
    {
        _suppressSettingsEvents = true;
        try
        {
            AutoCheckToggle.IsOn = settings.AutoCheckEnabled;
            FrequencyRow.Opacity = settings.AutoCheckEnabled ? 1.0 : 0.45;
            FrequencyPresetCombo.IsEnabled = settings.AutoCheckEnabled;
            CustomDaysBox.IsEnabled = settings.AutoCheckEnabled;
            CustomDaysBox.Value = Math.Clamp(settings.CheckIntervalDays, 1, 365);

            SelectFrequencyPreset(settings.CheckIntervalDays);
            SelectNotificationMode(settings.NotificationMode);

            SettingsSummaryText.Text = settings.AutoCheckEnabled
                ? $"Every {settings.CheckIntervalDays} {(settings.CheckIntervalDays == 1 ? "day" : "days")}"
                : "Auto-check off";

            if (!string.IsNullOrWhiteSpace(settings.LastCheckedUtc)
                && DateTimeOffset.TryParse(settings.LastCheckedUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var lastDto))
            {
                LastCheckedText.Text = $"Last checked: {lastDto.ToLocalTime():MMM d, yyyy 'at' h:mm tt}";
            }
            else
            {
                LastCheckedText.Text = "Last checked: Never";
            }
        }
        finally
        {
            _suppressSettingsEvents = false;
        }
    }

    private void SelectFrequencyPreset(int days)
    {
        string targetTag = days is 1 or 3 or 7 or 14 or 30 ? days.ToString(CultureInfo.InvariantCulture) : "custom";
        foreach (var item in FrequencyPresetCombo.Items)
        {
            if (item is ComboBoxItem cbi && string.Equals(cbi.Tag as string, targetTag, StringComparison.Ordinal))
            {
                FrequencyPresetCombo.SelectedItem = cbi;
                return;
            }
        }
    }

    private void SelectNotificationMode(UpdateNotificationMode mode)
    {
        string targetTag = ((int)mode).ToString(CultureInfo.InvariantCulture);
        foreach (var item in NotificationModeCombo.Items)
        {
            if (item is ComboBoxItem cbi && string.Equals(cbi.Tag as string, targetTag, StringComparison.Ordinal))
            {
                NotificationModeCombo.SelectedItem = cbi;
                return;
            }
        }
    }

    private void EmitUpdatedSettings()
    {
        if (_suppressSettingsEvents || _currentPayload is null) return;

        int days = double.IsNaN(CustomDaysBox.Value)
            ? SettingsService.DefaultUpdateCheckIntervalDays
            : Math.Clamp((int)Math.Round(CustomDaysBox.Value), 1, 365);

        UpdateNotificationMode mode = UpdateNotificationMode.Silent;
        if (NotificationModeCombo.SelectedItem is ComboBoxItem cbi
            && int.TryParse(cbi.Tag as string, out int parsedMode)
            && Enum.IsDefined(typeof(UpdateNotificationMode), parsedMode))
        {
            mode = (UpdateNotificationMode)parsedMode;
        }

        var updated = new UpdateSettings(
            AutoCheckEnabled: AutoCheckToggle.IsOn,
            CheckIntervalDays: days,
            NotificationMode: mode,
            LastCheckedUtc: _currentPayload.Settings.LastCheckedUtc,
            SkippedVersion: _currentPayload.Settings.SkippedVersion);

        SettingsSummaryText.Text = updated.AutoCheckEnabled
            ? $"Every {updated.CheckIntervalDays} {(updated.CheckIntervalDays == 1 ? "day" : "days")}"
            : "Auto-check off";

        SettingsChanged?.Invoke(this, updated);
    }

    private void AutoCheckToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressSettingsEvents) return;
        FrequencyRow.Opacity = AutoCheckToggle.IsOn ? 1.0 : 0.45;
        FrequencyPresetCombo.IsEnabled = AutoCheckToggle.IsOn;
        CustomDaysBox.IsEnabled = AutoCheckToggle.IsOn;
        EmitUpdatedSettings();
    }

    private void FrequencyPresetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSettingsEvents) return;
        if (FrequencyPresetCombo.SelectedItem is ComboBoxItem cbi
            && int.TryParse(cbi.Tag as string, out int presetDays))
        {
            _suppressSettingsEvents = true;
            CustomDaysBox.Value = presetDays;
            _suppressSettingsEvents = false;
            EmitUpdatedSettings();
        }
    }

    private void CustomDaysBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_suppressSettingsEvents || double.IsNaN(args.NewValue)) return;

        int days = Math.Clamp((int)Math.Round(args.NewValue), 1, 365);
        _suppressSettingsEvents = true;
        SelectFrequencyPreset(days);
        _suppressSettingsEvents = false;

        EmitUpdatedSettings();
    }

    private void NotificationModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSettingsEvents) return;
        EmitUpdatedSettings();
    }

    private void SettingsExpander_Expanding(Expander sender, ExpanderExpandingEventArgs args)
    {
        AdjustWindowHeightForLayout(isSettingsExpanded: true);
    }

    private void SettingsExpander_Collapsed(Expander sender, ExpanderCollapsedEventArgs args)
    {
        AdjustWindowHeightForLayout(isSettingsExpanded: false);
    }

    private void AdjustWindowHeightForLayout(bool isSettingsExpanded)
    {
        if (!_isVisible || _currentPayload is null) return;
        int desiredDipHeight = ComputeDesiredDipHeight(
            _currentPayload.Release is not null,
            isSettingsExpanded,
            StatusInfoBar.IsOpen,
            ProgressCard.Visibility == Visibility.Visible);
        if (_lastDesiredDipHeight == desiredDipHeight) return;

        _lastDesiredDipHeight = desiredDipHeight;
        PositionRelativeToTrayAnchor(_currentPayload.AnchorX, _currentPayload.AnchorY, desiredDipHeight);
    }

    private static int ComputeDesiredDipHeight(
        bool hasReleaseNotes,
        bool isSettingsExpanded,
        bool hasInfoBar,
        bool hasProgressCard)
    {
        if (hasReleaseNotes)
        {
            return isSettingsExpanded ? ExpandedWithNotesDipHeight : DefaultDipHeight;
        }

        int baseHeight = isSettingsExpanded ? CompactSettingsDipHeight : CompactCollapsedDipHeight;
        if (hasInfoBar) baseHeight += 68;
        if (hasProgressCard) baseHeight += 78;
        return baseHeight;
    }

    private void CheckNowButton_Click(object sender, RoutedEventArgs e)
    {
        CheckRequested?.Invoke(this, EventArgs.Empty);
    }

    private void PrimaryActionButton_Click(object sender, RoutedEventArgs e)
    {
        var payload = _currentPayload;
        if (payload?.Release is { IsUpdateAvailable: true } release)
        {
            if (!string.IsNullOrWhiteSpace(release.AssetDownloadUrl))
            {
                StartDownloadRequested?.Invoke(this, EventArgs.Empty);
            }
            else if (Uri.TryCreate(release.HtmlUrl, UriKind.Absolute, out var uri))
            {
                _ = Launcher.LaunchUriAsync(uri);
            }
        }
        else
        {
            CheckRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    private void DismissWindow()
    {
        if (_isClosing || !_isVisible) return;
        _isVisible = false;
        SystemBackdrop = null;
        _appWindow.Hide();
        WindowDismissed?.Invoke(this, EventArgs.Empty);
    }

    private void SecondaryButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPayload?.State == UpdateCheckState.Downloading)
        {
            CancelDownloadRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        DismissWindow();
    }

    private void SkipVersionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPayload?.Release is { IsUpdateAvailable: true } release)
        {
            SkipVersionRequested?.Invoke(this, release.LatestVersion);
        }
        DismissWindow();
    }

    private void ViewOnGitHubButton_Click(object sender, RoutedEventArgs e)
    {
        string url = _currentPayload?.Release?.HtmlUrl ?? DefaultReleasesUrl;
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
            CrashLogger.Log("UpdateWindow.ConfigureChrome", ex);
        }

        _presenter.IsMinimizable = false;
        _presenter.IsMaximizable = false;
        _presenter.IsResizable = true;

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
                TitleBarIcon.Source = new BitmapImage(new Uri(iconPath));
            }
        }
        catch
        {
            // Ignore if icon asset is unavailable.
        }
    }

    private void PositionRelativeToTrayAnchor(int? anchorX, int? anchorY, int desiredDipHeight)
    {
        nint hMon = anchorX.HasValue && anchorY.HasValue
            ? NativeMethods.MonitorFromPoint(new NativeMethods.POINT { X = anchorX.Value, Y = anchorY.Value }, NativeMethods.MONITOR_DEFAULTTONEAREST)
            : NativeMethods.MonitorFromWindow(_hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);

        double scale = GetEffectiveDpiScale(hMon);
        int width = (int)Math.Round(DefaultDipWidth * scale);
        int height = (int)Math.Round(desiredDipHeight * scale);
        int margin = (int)Math.Round(TrayAnchorMarginDip * scale);

        _presenter.PreferredMinimumWidth = (int)Math.Round(MinDipWidth * scale);
        _presenter.PreferredMinimumHeight = (int)Math.Round(Math.Min(MinDipHeight, desiredDipHeight) * scale);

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
                // Standard bottom taskbar: anchor right edge near tray icon / bottom-right corner consistently.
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
        // Hide instead of destroying so closing UpdateWindow never shuts down the WinUI 3
        // Application message loop when PreviewWindow has not been opened yet.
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
