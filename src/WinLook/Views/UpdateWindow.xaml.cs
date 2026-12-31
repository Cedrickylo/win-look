using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.UI;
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
using WinLook.Models;
using WinLook.Services;
using WinRT.Interop;

namespace WinLook.Views;

/// <summary>
/// Native Windows 11 WinUI 3 Updates &amp; Release Notes window with Mica backdrop,
/// dark/light theme sync, formatted GitHub release notes, update settings, and auto-update progress.
/// </summary>
public sealed partial class UpdateWindow : Window
{
    private const int DefaultDipWidth = 560;
    private const int DefaultDipHeight = 620;
    private const int MinDipWidth = 460;
    private const int MinDipHeight = 480;
    private const string DefaultReleasesUrl = "https://github.com/Cedrickylo/win-look/releases";

    private readonly UISettings _uiSettings = new();
    private readonly nint _hwnd;
    private readonly AppWindow _appWindow;
    private readonly OverlappedPresenter _presenter;

    private UpdateWindowPayload? _currentPayload;
    private string? _renderedReleaseNotesTag;
    private bool _suppressSettingsEvents;
    private bool _isEnergySaverActive;
    private bool _isClosing;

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
        CenterOnCurrentMonitor();

        _uiSettings.ColorValuesChanged += OnUiSettingsChanged;
        _uiSettings.AdvancedEffectsEnabledChanged += OnUiSettingsChanged;
        Closed += OnWindowClosed;
    }

    public void ApplyPayload(UpdateWindowPayload payload, bool bringToFront = false)
    {
        _currentPayload = payload;

        ApplySettingsToControls(payload.Settings);
        if (payload.FocusSettings)
        {
            SettingsExpander.IsExpanded = true;
        }

        UpdateVisualState(payload);

        if (bringToFront)
        {
            Activate();
            NativeMethods.SetForegroundWindow(_hwnd);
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
            StatusInfoBar.IsOpen = true;
        }
        else if (state == UpdateCheckState.Error)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Title = "Could Not Complete Update";
            StatusInfoBar.Message = progress?.ErrorDetail ?? progress?.StatusMessage ?? "An unexpected error occurred.";
            StatusInfoBar.IsOpen = true;
        }
        else if (state == UpdateCheckState.UpToDate)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Success;
            StatusInfoBar.Title = "Up to Date";
            StatusInfoBar.Message = progress?.StatusMessage ?? "You have the latest version of WinLook.";
            StatusInfoBar.IsOpen = true;
        }
        else
        {
            StatusInfoBar.IsOpen = false;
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
            SecondaryButton.IsEnabled = true;
        }
        else if (isUpdateReady)
        {
            PrimaryActionButton.IsEnabled = true;
            PrimaryActionButton.Content = "Open Release";
            SecondaryButton.Content = "Later";
            SecondaryButton.IsEnabled = true;
        }
        else
        {
            PrimaryActionButton.IsEnabled = true;
            PrimaryActionButton.Content = state is UpdateCheckState.Offline or UpdateCheckState.Error ? "Retry" : "Check Now";
            SecondaryButton.Content = "Close";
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

    private void SecondaryButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPayload?.State == UpdateCheckState.Downloading)
        {
            CancelDownloadRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        Close();
    }

    private void SkipVersionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPayload?.Release is { IsUpdateAvailable: true } release)
        {
            SkipVersionRequested?.Invoke(this, release.LatestVersion);
        }
        Close();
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
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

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

    private void CenterOnCurrentMonitor()
    {
        double scale = GetDpiScale();
        int width = (int)Math.Round(DefaultDipWidth * scale);
        int height = (int)Math.Round(DefaultDipHeight * scale);
        _presenter.PreferredMinimumWidth = (int)Math.Round(MinDipWidth * scale);
        _presenter.PreferredMinimumHeight = (int)Math.Round(MinDipHeight * scale);

        nint hMon = NativeMethods.MonitorFromWindow(_hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
        var mi = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (NativeMethods.GetMonitorInfoW(hMon, ref mi))
        {
            var work = mi.rcWork;
            width = Math.Min(width, (int)(work.Width * 0.90));
            height = Math.Min(height, (int)(work.Height * 0.90));
            int x = work.Left + Math.Max(0, (work.Width - width) / 2);
            int y = work.Top + Math.Max(0, (work.Height - height) / 2);
            _appWindow.MoveAndResize(new RectInt32(x, y, width, height));
        }
        else
        {
            _appWindow.Resize(new SizeInt32(width, height));
        }
    }

    private double GetDpiScale()
    {
        uint dpi = NativeMethods.GetDpiForWindow(_hwnd);
        return dpi >= 96 ? dpi / 96.0 : 1.0;
    }

    private void OnUiSettingsChanged(UISettings sender, object args)
    {
        DispatcherQueue.TryEnqueue(ApplySystemVisualSettings);
    }

    private unsafe void ApplySystemVisualSettings()
    {
        if (_isClosing) return;

        bool isDark = ReadWindowsIsDarkAppMode();
        bool useMica = ReadWindowsTransparencyEnabled();

        RootGrid.RequestedTheme = isDark ? ElementTheme.Dark : ElementTheme.Light;

        int useDarkImmersive = isDark ? 1 : 0;
        NativeMethods.DwmSetWindowAttribute(_hwnd, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, &useDarkImmersive, sizeof(int));

        var titleBar = _appWindow.TitleBar;
        titleBar.ButtonBackgroundColor = Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        titleBar.ButtonForegroundColor = isDark ? Color.FromArgb(255, 240, 240, 240) : Color.FromArgb(255, 28, 28, 28);
        titleBar.ButtonHoverForegroundColor = isDark ? Colors.White : Colors.Black;
        titleBar.ButtonHoverBackgroundColor = isDark ? Color.FromArgb(24, 255, 255, 255) : Color.FromArgb(16, 0, 0, 0);

        if (useMica)
        {
            if (SystemBackdrop is not MicaBackdrop)
            {
                SystemBackdrop = new MicaBackdrop();
            }
            SolidFallbackLayer.Opacity = 0;
        }
        else
        {
            SystemBackdrop = null;
            SolidFallbackLayer.Background = new SolidColorBrush(isDark
                ? Color.FromArgb(255, 32, 32, 32)
                : Color.FromArgb(255, 243, 243, 243));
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

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", writable: false);
            if (key?.GetValue("EnableTransparency") is int enableTransparency)
            {
                return enableTransparency != 0;
            }
        }
        catch { }

        return _uiSettings.AdvancedEffectsEnabled;
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        if (_isClosing) return;
        _isClosing = true;

        _uiSettings.ColorValuesChanged -= OnUiSettingsChanged;
        _uiSettings.AdvancedEffectsEnabledChanged -= OnUiSettingsChanged;
        WindowDismissed?.Invoke(this, EventArgs.Empty);
    }
}
