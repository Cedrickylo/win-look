using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using WinLook.Host.Interop;
using WinLook.Ipc;
using WinLook.Models;
using WinLook.Services;

namespace WinLook.Host.Services;

/// <summary>
/// Pure Win32 Shell_NotifyIconW system tray icon with native Windows 11 dark/light popup menu.
/// Owns the hidden message window and cross-thread dispatch queue for the Win32 host.
/// </summary>
public sealed unsafe class TrayIconService : IDisposable
{
    private const uint TrayCallbackMessage = HostNativeMethods.WM_APP + 100;
    private const uint DispatchQueueMessage = HostNativeMethods.WM_APP + 101;
    private const uint TrayIconId = 1;
    private const string WindowClassName = "WinLook_TrayMessageWindow_v1";

    private const uint CmdKeepAwakeOff = 1001;
    private const uint CmdKeepAwakeSystem = 1002;
    private const uint CmdKeepAwakeDisplay = 1003;

    private const uint CmdPresetIndefinite = 1101;
    private const uint CmdPreset30m = 1102;
    private const uint CmdPreset1h = 1103;
    private const uint CmdPreset2h = 1104;

    private const uint CmdToggleQuickPreview = 1201;
    private const uint CmdRestartQuickPreview = 1207;
    private const uint CmdToggleAlwaysOnTop = 1202;
    private const uint CmdToggleCloseOnFocusLost = 1203;
    private const uint CmdToggleAutoPlayMedia = 1204;
    private const uint CmdToggleAutoResizeToContent = 1206;
    private const uint CmdToggleStartup = 1205;

    private const uint CmdUpdateAvailableBanner = 1300;
    private const uint CmdCheckForUpdatesNow = 1301;
    private const uint CmdUpdateAutoOff = 1310;
    private const uint CmdUpdateEvery1Day = 1311;
    private const uint CmdUpdateEvery3Days = 1312;
    private const uint CmdUpdateEvery7Days = 1313;
    private const uint CmdUpdateEvery14Days = 1314;
    private const uint CmdUpdateEvery30Days = 1315;
    private const uint CmdUpdateCustomInterval = 1316;
    private const uint CmdToggleSilentUpdateNotif = 1320;
    private const uint CmdOpenUpdateSettings = 1321;

    private const uint CmdAbout = 1900;
    private const uint CmdExit = 1999;

    private readonly ConcurrentQueue<Action> _dispatchQueue = new();
    private readonly HostNativeMethods.WndProc _wndProcDelegate;
    private readonly uint _taskbarCreatedMsg;

    private KeepAwakeService? _keepAwake;
    private StartupService? _startup;
    private SettingsService? _settings;
    private WorkerSupervisor? _supervisor;
    private UpdateService? _updates;
    private Action? _onExitRequested;

    private nint _hwnd;
    private nint _hIcon;
    private bool _iconAdded;
    private bool _sessionNotificationRegistered;
    private bool _disposed;
    private (int X, int Y)? _lastTrayMenuPoint;

    public TrayIconService()
    {
        _wndProcDelegate = WndProc;
        _taskbarCreatedMsg = HostNativeMethods.RegisterWindowMessageW("TaskbarCreated");

        SyncSystemMenuTheme();
        CreateMessageWindow();
    }

    public void Attach(
        KeepAwakeService keepAwake,
        StartupService startup,
        SettingsService settings,
        WorkerSupervisor supervisor,
        UpdateService updates,
        Action onExitRequested)
    {
        _keepAwake = keepAwake;
        _startup = startup;
        _settings = settings;
        _supervisor = supervisor;
        _updates = updates;
        _onExitRequested = onExitRequested;

        _keepAwake.StateChanged += OnKeepAwakeStateChanged;
        _keepAwake.TooltipRefreshRequested += OnKeepAwakeTooltipRefreshRequested;
        _supervisor.StatusChanged += OnWorkerStatusChanged;
        _updates.StateChanged += OnUpdateStateChanged;
        _updates.SetTrayAnchorProvider(GetTrayAnchorPoint);

        AddOrUpdateTrayIcon();
    }

    public (int X, int Y)? GetTrayAnchorPoint()
    {
        if (_hwnd != 0 && _iconAdded)
        {
            var id = new HostNativeMethods.NOTIFYICONIDENTIFIER
            {
                cbSize = (uint)Marshal.SizeOf<HostNativeMethods.NOTIFYICONIDENTIFIER>(),
                hWnd = _hwnd,
                uID = TrayIconId,
            };

            if (HostNativeMethods.Shell_NotifyIconGetRect(ref id, out var rect) == 0
                && rect.Width > 0 && rect.Height > 0)
            {
                return (rect.Left + (rect.Width / 2), rect.Top);
            }
        }

        return _lastTrayMenuPoint;
    }

    public void Dispatch(Action action)
    {
        if (_disposed || _hwnd == 0) return;
        _dispatchQueue.Enqueue(action);
        HostNativeMethods.PostMessageW(_hwnd, DispatchQueueMessage, 0, 0);
    }

    private static void SyncSystemMenuTheme()
    {
        try
        {
            bool isLightSystem = IsLightTaskbarTheme();
            HostNativeMethods.SetPreferredAppMode(isLightSystem
                ? HostNativeMethods.PreferredAppMode.ForceLight
                : HostNativeMethods.PreferredAppMode.ForceDark);
            HostNativeMethods.FlushMenuThemes();
        }
        catch
        {
            // Ignore on builds where uxtheme ordinals differ.
        }
    }

    private void CreateMessageWindow()
    {
        var hInstance = HostNativeMethods.GetModuleHandleW(null);
        var wc = new HostNativeMethods.WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<HostNativeMethods.WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
            hInstance = hInstance,
            lpszClassName = WindowClassName,
        };

        HostNativeMethods.RegisterClassExW(ref wc);

        _hwnd = HostNativeMethods.CreateWindowExW(
            0,
            WindowClassName,
            "WinLook Tray Host",
            HostNativeMethods.WS_OVERLAPPED,
            0, 0, 0, 0,
            0,
            0,
            hInstance,
            0);

        if (_hwnd != 0)
        {
            _sessionNotificationRegistered = HostNativeMethods.WTSRegisterSessionNotification(
                _hwnd,
                HostNativeMethods.NOTIFY_FOR_THIS_SESSION);
        }
    }

    private void OnKeepAwakeStateChanged(object? sender, KeepAwakeState state)
    {
        if (!_disposed)
        {
            AddOrUpdateTrayIcon();
        }
    }

    private void OnKeepAwakeTooltipRefreshRequested(object? sender, EventArgs e)
    {
        if (!_disposed)
        {
            UpdateTrayTooltipOnly();
        }
    }

    private void OnWorkerStatusChanged(object? sender, WorkerStatus status)
    {
        if (!_disposed)
        {
            AddOrUpdateTrayIcon();
        }
    }

    private void OnUpdateStateChanged(object? sender, EventArgs e)
    {
        if (!_disposed)
        {
            AddOrUpdateTrayIcon();
        }
    }

    private void AddOrUpdateTrayIcon()
    {
        if (_hwnd == 0 || _keepAwake is null || _supervisor is null) return;

        var state = _keepAwake.CurrentState;
        bool isLightTaskbar = IsLightTaskbarTheme();

        nint newIcon = CreateTrayIconHandle(isLightTaskbar, state.IsActive, state.Mode == KeepAwakeMode.KeepDisplayAwake);
        nint oldIcon = _hIcon;
        _hIcon = newIcon;

        string tooltip = BuildTrayTooltip(state);

        var nid = new HostNativeMethods.NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<HostNativeMethods.NOTIFYICONDATAW>(),
            hWnd = _hwnd,
            uID = TrayIconId,
            uFlags = HostNativeMethods.NIF_MESSAGE | HostNativeMethods.NIF_ICON | HostNativeMethods.NIF_TIP | HostNativeMethods.NIF_SHOWTIP,
            uCallbackMessage = TrayCallbackMessage,
            hIcon = _hIcon,
            szTip = tooltip,
        };

        if (!_iconAdded)
        {
            if (HostNativeMethods.Shell_NotifyIconW(HostNativeMethods.NIM_ADD, ref nid))
            {
                _iconAdded = true;
                nid.uTimeoutOrVersion = HostNativeMethods.NOTIFYICON_VERSION_4;
                HostNativeMethods.Shell_NotifyIconW(HostNativeMethods.NIM_SETVERSION, ref nid);
            }
        }
        else
        {
            HostNativeMethods.Shell_NotifyIconW(HostNativeMethods.NIM_MODIFY, ref nid);
        }

        if (oldIcon != 0)
        {
            HostNativeMethods.DestroyIcon(oldIcon);
        }
    }

    private void UpdateTrayTooltipOnly()
    {
        if (_hwnd == 0 || !_iconAdded || _keepAwake is null || _supervisor is null) return;

        var nid = new HostNativeMethods.NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<HostNativeMethods.NOTIFYICONDATAW>(),
            hWnd = _hwnd,
            uID = TrayIconId,
            uFlags = HostNativeMethods.NIF_TIP | HostNativeMethods.NIF_SHOWTIP,
            szTip = BuildTrayTooltip(_keepAwake.CurrentState),
        };

        HostNativeMethods.Shell_NotifyIconW(HostNativeMethods.NIM_MODIFY, ref nid);
    }

    private string BuildTrayTooltip(KeepAwakeState state)
    {
        string previewStatus = _supervisor?.Status switch
        {
            WorkerStatus.CrashedPaused => "Quick Preview: Paused (Crashed)",
            WorkerStatus.Suspended => "Quick Preview: Off (Suspended)",
            WorkerStatus.Stopped => "Quick Preview: Off",
            _ => _supervisor?.IsQuickPreviewEnabled == true ? "Quick Preview: On" : "Quick Preview: Off",
        };

        string updateSuffix = _updates?.PendingUpdate is { } pending
            ? $"\nUpdate Available: v{pending.LatestVersion}"
            : string.Empty;

        string tooltip = $"WinLook\n{state.ToTooltipSuffix()}\n{previewStatus}{updateSuffix}";
        return tooltip.Length >= 127 ? tooltip[..127] : tooltip;
    }

    private nint WndProc(nint hWnd, uint msg, nint wParam, nint lParam)
    {
        if (msg == DispatchQueueMessage)
        {
            while (_dispatchQueue.TryDequeue(out var action))
            {
                action();
            }
            return 0;
        }
        if (msg == TrayCallbackMessage)
        {
            uint evt = (uint)(lParam.ToInt64() & 0xFFFF);
            if (evt is HostNativeMethods.WM_RBUTTONUP or HostNativeMethods.WM_CONTEXTMENU)
            {
                ShowContextMenu();
                return 0;
            }
        }
        else if (msg == _taskbarCreatedMsg && _taskbarCreatedMsg != 0)
        {
            _iconAdded = false;
            AddOrUpdateTrayIcon();
            return 0;
        }
        else if (msg is HostNativeMethods.WM_SETTINGCHANGE or HostNativeMethods.WM_THEMECHANGED or HostNativeMethods.WM_DWMCOLORIZATIONCOLORCHANGED)
        {
            SyncSystemMenuTheme();
            AddOrUpdateTrayIcon();
            _supervisor?.NotifyAppearanceChanged();
        }
        else if (msg == HostNativeMethods.WM_POWERBROADCAST)
        {
            nuint powerEvent = unchecked((nuint)wParam);
            if (powerEvent is HostNativeMethods.PBT_APMRESUMEAUTOMATIC
                or HostNativeMethods.PBT_APMRESUMESUSPEND
                or HostNativeMethods.PBT_APMPOWERSTATUSCHANGE)
            {
                _keepAwake?.ReassertActiveState();
            }
        }
        else if (msg == HostNativeMethods.WM_WTSSESSION_CHANGE)
        {
            if (unchecked((nuint)wParam) == HostNativeMethods.WTS_SESSION_UNLOCK)
            {
                _keepAwake?.ReassertActiveState();
            }
        }
        else if (msg == HostNativeMethods.WM_QUERYENDSESSION)
        {
            return 1;
        }
        else if (msg == HostNativeMethods.WM_CLOSE || (msg == HostNativeMethods.WM_ENDSESSION && wParam != 0))
        {
            _onExitRequested?.Invoke();
            return 0;
        }

        return HostNativeMethods.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private void ShowContextMenu()
    {
        if (_hwnd == 0 || _keepAwake is null || _startup is null || _settings is null || _supervisor is null) return;

        SyncSystemMenuTheme();

        var state = _keepAwake.CurrentState;
        bool quickPreviewOn = _supervisor.IsQuickPreviewEnabled;
        bool crashedPaused = _supervisor.Status == WorkerStatus.CrashedPaused;
        bool alwaysOnTopOn = _settings.GetAlwaysOnTop();
        bool closeOnFocusLostOn = _settings.GetCloseOnFocusLost();
        bool autoPlayMediaOn = _settings.GetAutoPlayMedia();
        bool autoResizeOn = _settings.GetAutoResizeToContent();
        bool startupOn = _startup.IsEnabled();
        var pendingUpdate = _updates?.PendingUpdate;
        bool autoUpdateOn = _settings.GetAutoUpdateEnabled();
        int updateDays = _settings.GetUpdateCheckIntervalDays();
        var notifMode = _settings.GetUpdateNotificationMode();

        nint hMenu = HostNativeMethods.CreatePopupMenu();
        nint hKeepAwakeMenu = HostNativeMethods.CreatePopupMenu();
        nint hPreviewOptionsMenu = HostNativeMethods.CreatePopupMenu();
        nint hUpdatesMenu = HostNativeMethods.CreatePopupMenu();
        if (hMenu == 0 || hKeepAwakeMenu == 0 || hPreviewOptionsMenu == 0 || hUpdatesMenu == 0)
        {
            if (hMenu != 0) HostNativeMethods.DestroyMenu(hMenu);
            if (hKeepAwakeMenu != 0) HostNativeMethods.DestroyMenu(hKeepAwakeMenu);
            if (hPreviewOptionsMenu != 0) HostNativeMethods.DestroyMenu(hPreviewOptionsMenu);
            if (hUpdatesMenu != 0) HostNativeMethods.DestroyMenu(hUpdatesMenu);
            return;
        }

        try
        {
            HostNativeMethods.AppendMenuW(hKeepAwakeMenu, HostNativeMethods.MF_STRING, CmdKeepAwakeOff, "Off");
            HostNativeMethods.AppendMenuW(hKeepAwakeMenu, HostNativeMethods.MF_STRING, CmdKeepAwakeSystem, "Keep System Awake");
            HostNativeMethods.AppendMenuW(hKeepAwakeMenu, HostNativeMethods.MF_STRING, CmdKeepAwakeDisplay, "Keep Display Awake");

            uint activeModeCmd = state.Mode switch
            {
                KeepAwakeMode.KeepSystemAwake => CmdKeepAwakeSystem,
                KeepAwakeMode.KeepDisplayAwake => CmdKeepAwakeDisplay,
                _ => CmdKeepAwakeOff,
            };
            HostNativeMethods.CheckMenuRadioItem(hKeepAwakeMenu, CmdKeepAwakeOff, CmdKeepAwakeDisplay, activeModeCmd, HostNativeMethods.MF_BYCOMMAND);

            HostNativeMethods.AppendMenuW(hKeepAwakeMenu, HostNativeMethods.MF_SEPARATOR, 0, null);

            HostNativeMethods.AppendMenuW(hKeepAwakeMenu, HostNativeMethods.MF_STRING, CmdPresetIndefinite, "Duration: Indefinite");
            HostNativeMethods.AppendMenuW(hKeepAwakeMenu, HostNativeMethods.MF_STRING, CmdPreset30m, "Duration: 30 minutes");
            HostNativeMethods.AppendMenuW(hKeepAwakeMenu, HostNativeMethods.MF_STRING, CmdPreset1h, "Duration: 1 hour");
            HostNativeMethods.AppendMenuW(hKeepAwakeMenu, HostNativeMethods.MF_STRING, CmdPreset2h, "Duration: 2 hours");

            uint activePresetCmd = state.Preset switch
            {
                KeepAwakePreset.Minutes30 => CmdPreset30m,
                KeepAwakePreset.Hours1 => CmdPreset1h,
                KeepAwakePreset.Hours2 => CmdPreset2h,
                _ => CmdPresetIndefinite,
            };
            HostNativeMethods.CheckMenuRadioItem(hKeepAwakeMenu, CmdPresetIndefinite, CmdPreset2h, activePresetCmd, HostNativeMethods.MF_BYCOMMAND);

            string presetShort = state.Preset switch
            {
                KeepAwakePreset.Minutes30 => "30m",
                KeepAwakePreset.Hours1 => "1h",
                KeepAwakePreset.Hours2 => "2h",
                _ => string.Empty,
            };
            string keepAwakeLabel = state.Mode switch
            {
                KeepAwakeMode.KeepSystemAwake => presetShort.Length > 0 ? $"Keep Awake (System · {presetShort})" : "Keep Awake (System)",
                KeepAwakeMode.KeepDisplayAwake => presetShort.Length > 0 ? $"Keep Awake (Display · {presetShort})" : "Keep Awake (Display)",
                _ => "Keep Awake (Off)",
            };

            uint onTopFlags = HostNativeMethods.MF_STRING | (alwaysOnTopOn ? HostNativeMethods.MF_CHECKED : HostNativeMethods.MF_UNCHECKED);
            HostNativeMethods.AppendMenuW(hPreviewOptionsMenu, onTopFlags, CmdToggleAlwaysOnTop, "Keep Preview Always on Top");

            uint focusLostFlags = HostNativeMethods.MF_STRING | (closeOnFocusLostOn ? HostNativeMethods.MF_CHECKED : HostNativeMethods.MF_UNCHECKED);
            HostNativeMethods.AppendMenuW(hPreviewOptionsMenu, focusLostFlags, CmdToggleCloseOnFocusLost, "Close When Focus Lost");

            uint autoPlayFlags = HostNativeMethods.MF_STRING | (autoPlayMediaOn ? HostNativeMethods.MF_CHECKED : HostNativeMethods.MF_UNCHECKED);
            HostNativeMethods.AppendMenuW(hPreviewOptionsMenu, autoPlayFlags, CmdToggleAutoPlayMedia, "Auto-Play Media");

            uint autoResizeFlags = HostNativeMethods.MF_STRING | (autoResizeOn ? HostNativeMethods.MF_CHECKED : HostNativeMethods.MF_UNCHECKED);
            HostNativeMethods.AppendMenuW(hPreviewOptionsMenu, autoResizeFlags, CmdToggleAutoResizeToContent, "Auto-Resize Window to Content");

            // Build Updates submenu
            string checkNowLabel = pendingUpdate is not null
                ? $"View Update (v{pendingUpdate.LatestVersion})..."
                : "Check for Updates Now";
            HostNativeMethods.AppendMenuW(hUpdatesMenu, HostNativeMethods.MF_STRING, CmdCheckForUpdatesNow, checkNowLabel);
            HostNativeMethods.AppendMenuW(hUpdatesMenu, HostNativeMethods.MF_SEPARATOR, 0, null);

            HostNativeMethods.AppendMenuW(hUpdatesMenu, HostNativeMethods.MF_STRING, CmdUpdateAutoOff, "Auto-Check: Off");
            HostNativeMethods.AppendMenuW(hUpdatesMenu, HostNativeMethods.MF_STRING, CmdUpdateEvery1Day, "Check Every Day");
            HostNativeMethods.AppendMenuW(hUpdatesMenu, HostNativeMethods.MF_STRING, CmdUpdateEvery3Days, "Check Every 3 Days");
            HostNativeMethods.AppendMenuW(hUpdatesMenu, HostNativeMethods.MF_STRING, CmdUpdateEvery7Days, "Check Every 7 Days");
            HostNativeMethods.AppendMenuW(hUpdatesMenu, HostNativeMethods.MF_STRING, CmdUpdateEvery14Days, "Check Every 14 Days");
            HostNativeMethods.AppendMenuW(hUpdatesMenu, HostNativeMethods.MF_STRING, CmdUpdateEvery30Days, "Check Every 30 Days");

            bool isPresetDay = updateDays is 1 or 3 or 7 or 14 or 30;
            string customLabel = autoUpdateOn && !isPresetDay
                ? $"Every {updateDays} Days (Custom)..."
                : "Custom Interval...";
            HostNativeMethods.AppendMenuW(hUpdatesMenu, HostNativeMethods.MF_STRING, CmdUpdateCustomInterval, customLabel);

            uint activeUpdateScheduleCmd = !autoUpdateOn
                ? CmdUpdateAutoOff
                : updateDays switch
                {
                    1 => CmdUpdateEvery1Day,
                    3 => CmdUpdateEvery3Days,
                    7 => CmdUpdateEvery7Days,
                    14 => CmdUpdateEvery14Days,
                    30 => CmdUpdateEvery30Days,
                    _ => CmdUpdateCustomInterval,
                };
            HostNativeMethods.CheckMenuRadioItem(hUpdatesMenu, CmdUpdateAutoOff, CmdUpdateCustomInterval, activeUpdateScheduleCmd, HostNativeMethods.MF_BYCOMMAND);

            HostNativeMethods.AppendMenuW(hUpdatesMenu, HostNativeMethods.MF_SEPARATOR, 0, null);
            uint silentNotifFlags = HostNativeMethods.MF_STRING | (notifMode == UpdateNotificationMode.Silent ? HostNativeMethods.MF_CHECKED : HostNativeMethods.MF_UNCHECKED);
            HostNativeMethods.AppendMenuW(hUpdatesMenu, silentNotifFlags, CmdToggleSilentUpdateNotif, "Silent Update Notifications");
            HostNativeMethods.AppendMenuW(hUpdatesMenu, HostNativeMethods.MF_STRING, CmdOpenUpdateSettings, "Update Settings...");

            if (pendingUpdate is not null)
            {
                HostNativeMethods.AppendMenuW(hMenu, HostNativeMethods.MF_STRING, CmdUpdateAvailableBanner, $"Update Available (v{pendingUpdate.LatestVersion})...");
                HostNativeMethods.AppendMenuW(hMenu, HostNativeMethods.MF_SEPARATOR, 0, null);
            }

            if (crashedPaused)
            {
                HostNativeMethods.AppendMenuW(hMenu, HostNativeMethods.MF_STRING, CmdRestartQuickPreview, "Restart Quick Preview (Paused)");
            }

            uint previewFlags = HostNativeMethods.MF_STRING | (quickPreviewOn && !crashedPaused ? HostNativeMethods.MF_CHECKED : HostNativeMethods.MF_UNCHECKED);
            HostNativeMethods.AppendMenuW(hMenu, previewFlags, CmdToggleQuickPreview, "Spacebar Quick Preview");
            HostNativeMethods.AppendMenuW(hMenu, HostNativeMethods.MF_POPUP, (nuint)hKeepAwakeMenu, keepAwakeLabel);
            HostNativeMethods.AppendMenuW(hMenu, HostNativeMethods.MF_POPUP, (nuint)hPreviewOptionsMenu, "Preview Options");

            string updatesMenuLabel = !autoUpdateOn
                ? "Updates (Auto-Check Off)"
                : pendingUpdate is not null
                    ? $"Updates (v{pendingUpdate.LatestVersion} Ready)"
                    : $"Updates (Every {updateDays}d)";
            HostNativeMethods.AppendMenuW(hMenu, HostNativeMethods.MF_POPUP, (nuint)hUpdatesMenu, updatesMenuLabel);

            uint startupFlags = HostNativeMethods.MF_STRING | (startupOn ? HostNativeMethods.MF_CHECKED : HostNativeMethods.MF_UNCHECKED);
            HostNativeMethods.AppendMenuW(hMenu, startupFlags, CmdToggleStartup, "Run on Startup");

            HostNativeMethods.AppendMenuW(hMenu, HostNativeMethods.MF_SEPARATOR, 0, null);
            HostNativeMethods.AppendMenuW(hMenu, HostNativeMethods.MF_STRING, CmdAbout, "About WinLook...");
            HostNativeMethods.AppendMenuW(hMenu, HostNativeMethods.MF_STRING, CmdExit, "Exit");

            HostNativeMethods.GetCursorPos(out var pt);
            _lastTrayMenuPoint = (pt.X, pt.Y);
            HostNativeMethods.SetForegroundWindow(_hwnd);

            uint selected = HostNativeMethods.TrackPopupMenuEx(
                hMenu,
                HostNativeMethods.TPM_LEFTALIGN | HostNativeMethods.TPM_RIGHTBUTTON | HostNativeMethods.TPM_RETURNCMD | HostNativeMethods.TPM_NONOTIFY,
                pt.X,
                pt.Y,
                _hwnd,
                0);

            HostNativeMethods.PostMessageW(_hwnd, 0, 0, 0);

            HandleMenuCommand(selected, quickPreviewOn, alwaysOnTopOn, closeOnFocusLostOn, autoPlayMediaOn, autoResizeOn, startupOn, notifMode, pt);
        }
        finally
        {
            HostNativeMethods.DestroyMenu(hMenu);
        }
    }

    private void HandleMenuCommand(
        uint cmd,
        bool quickPreviewOn,
        bool alwaysOnTopOn,
        bool closeOnFocusLostOn,
        bool autoPlayMediaOn,
        bool autoResizeOn,
        bool startupOn,
        UpdateNotificationMode notifMode,
        HostNativeMethods.POINT menuAnchorPt)
    {
        if (_keepAwake is null || _startup is null || _settings is null || _supervisor is null) return;
        var trayAnchor = GetTrayAnchorPoint() ?? (menuAnchorPt.X, menuAnchorPt.Y);

        switch (cmd)
        {
            case CmdKeepAwakeOff:
                _keepAwake.SetMode(KeepAwakeMode.Off);
                break;
            case CmdKeepAwakeSystem:
                _keepAwake.SetMode(KeepAwakeMode.KeepSystemAwake);
                break;
            case CmdKeepAwakeDisplay:
                _keepAwake.SetMode(KeepAwakeMode.KeepDisplayAwake);
                break;
            case CmdPresetIndefinite:
                _keepAwake.SetPreset(KeepAwakePreset.Indefinite);
                break;
            case CmdPreset30m:
                _keepAwake.SetPreset(KeepAwakePreset.Minutes30);
                break;
            case CmdPreset1h:
                _keepAwake.SetPreset(KeepAwakePreset.Hours1);
                break;
            case CmdPreset2h:
                _keepAwake.SetPreset(KeepAwakePreset.Hours2);
                break;
            case CmdToggleQuickPreview:
                _supervisor.SetQuickPreviewEnabled(!quickPreviewOn);
                AddOrUpdateTrayIcon();
                break;
            case CmdRestartQuickPreview:
                _supervisor.RestartWorker();
                AddOrUpdateTrayIcon();
                break;
            case CmdToggleAlwaysOnTop:
                _settings.SetAlwaysOnTop(!alwaysOnTopOn);
                _supervisor.PushSettings();
                break;
            case CmdToggleCloseOnFocusLost:
                _settings.SetCloseOnFocusLost(!closeOnFocusLostOn);
                _supervisor.PushSettings();
                break;
            case CmdToggleAutoPlayMedia:
                _settings.SetAutoPlayMedia(!autoPlayMediaOn);
                _supervisor.PushSettings();
                break;
            case CmdToggleAutoResizeToContent:
                _settings.SetAutoResizeToContent(!autoResizeOn);
                _supervisor.PushSettings();
                break;
            case CmdToggleStartup:
                _startup.SetEnabled(!startupOn);
                break;
            case CmdUpdateAvailableBanner:
                _updates?.OpenUpdateWindow(focusSettings: false, triggerCheckIfIdle: false, anchorX: trayAnchor.X, anchorY: trayAnchor.Y);
                break;
            case CmdCheckForUpdatesNow:
                if (_updates?.PendingUpdate is not null)
                {
                    _updates.OpenUpdateWindow(focusSettings: false, triggerCheckIfIdle: false, anchorX: trayAnchor.X, anchorY: trayAnchor.Y);
                }
                else
                {
                    _updates?.CheckForUpdatesManual(anchorX: trayAnchor.X, anchorY: trayAnchor.Y);
                }
                break;
            case CmdUpdateAutoOff:
                _updates?.SetAutoCheckSchedule(enabled: false);
                break;
            case CmdUpdateEvery1Day:
                _updates?.SetAutoCheckSchedule(enabled: true, intervalDays: 1);
                break;
            case CmdUpdateEvery3Days:
                _updates?.SetAutoCheckSchedule(enabled: true, intervalDays: 3);
                break;
            case CmdUpdateEvery7Days:
                _updates?.SetAutoCheckSchedule(enabled: true, intervalDays: 7);
                break;
            case CmdUpdateEvery14Days:
                _updates?.SetAutoCheckSchedule(enabled: true, intervalDays: 14);
                break;
            case CmdUpdateEvery30Days:
                _updates?.SetAutoCheckSchedule(enabled: true, intervalDays: 30);
                break;
            case CmdUpdateCustomInterval:
            case CmdOpenUpdateSettings:
                _updates?.OpenUpdateWindow(focusSettings: true, triggerCheckIfIdle: false, anchorX: trayAnchor.X, anchorY: trayAnchor.Y);
                break;
            case CmdToggleSilentUpdateNotif:
                _updates?.SetNotificationMode(notifMode == UpdateNotificationMode.Silent
                    ? UpdateNotificationMode.WithSound
                    : UpdateNotificationMode.Silent);
                break;
            case CmdAbout:
                _supervisor.SendOpenAboutWindow(new AboutWindowPayload(
                    AppVersion: _updates?.CurrentVersion ?? "1.1.0",
                    Architecture: RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
                    IsPortableMode: UpdateInstaller.IsPortableInstallation(),
                    AnchorX: trayAnchor.X,
                    AnchorY: trayAnchor.Y));
                break;
            case CmdExit:
                _onExitRequested?.Invoke();
                break;
        }
    }

    private static bool IsLightTaskbarTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("SystemUsesLightTheme") is int val)
            {
                return val != 0;
            }
        }
        catch
        {
            // Default to dark taskbar.
        }
        return false;
    }

    private static nint CreateTrayIconHandle(bool isLightTaskbar, bool keepAwakeActive, bool displayAwake)
    {
        const int size = 32;
        var bmi = new HostNativeMethods.BITMAPINFO
        {
            bmiHeader = new HostNativeMethods.BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<HostNativeMethods.BITMAPINFOHEADER>(),
                biWidth = size,
                biHeight = -size,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = HostNativeMethods.BI_RGB,
            }
        };

        nint hBitmap = HostNativeMethods.CreateDIBSection(0, ref bmi, HostNativeMethods.DIB_RGB_COLORS, out nint bits, 0, 0);
        if (hBitmap == 0 || bits == 0) return 0;

        nint hMask = HostNativeMethods.CreateBitmap(size, size, 1, 1, 0);
        try
        {
            uint* pixels = (uint*)bits;
            byte fgR = isLightTaskbar ? (byte)28 : (byte)245;
            byte fgG = isLightTaskbar ? (byte)28 : (byte)245;
            byte fgB = isLightTaskbar ? (byte)28 : (byte)245;

            byte acR = displayAwake ? (byte)0x00 : (byte)0x4C;
            byte acG = displayAwake ? (byte)0x78 : (byte)0xC2;
            byte acB = displayAwake ? (byte)0xD4 : (byte)0xFF;
            if (!isLightTaskbar && displayAwake)
            {
                acR = 0x60;
                acG = 0xCD;
                acB = 0xFF;
            }

            float cx = 15.5f;
            float cy = 15.5f;

            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float dx = MathF.Abs(x - cx);
                    float dy = MathF.Abs(y - cy);

                    float qx = dx - 7.0f;
                    float qy = dy - 7.0f;
                    float outerDist = MathF.Sqrt(MathF.Max(qx, 0) * MathF.Max(qx, 0) + MathF.Max(qy, 0) * MathF.Max(qy, 0))
                                      + MathF.Min(MathF.Max(qx, qy), 0) - 4.5f;

                    float strokeAlpha = 0f;
                    float strokeDist = MathF.Abs(outerDist) - 1.15f;
                    if (strokeDist < 0.8f)
                    {
                        strokeAlpha = Math.Clamp(0.8f - strokeDist, 0f, 1f);
                    }

                    float r = MathF.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy));
                    float innerAlpha = 0f;
                    bool useAccent = false;

                    if (keepAwakeActive)
                    {
                        float dotDist = r - 4.2f;
                        if (dotDist < 0.8f)
                        {
                            innerAlpha = Math.Clamp(0.8f - dotDist, 0f, 1f);
                            useAccent = true;
                        }
                    }
                    else
                    {
                        float ringDist = MathF.Abs(r - 4.2f) - 1.0f;
                        if (ringDist < 0.8f)
                        {
                            innerAlpha = Math.Clamp(0.8f - ringDist, 0f, 1f);
                        }
                    }

                    float a = MathF.Max(strokeAlpha, innerAlpha);
                    if (a <= 0.01f)
                    {
                        pixels[y * size + x] = 0;
                        continue;
                    }

                    byte rCh = useAccent && innerAlpha >= strokeAlpha ? acR : fgR;
                    byte gCh = useAccent && innerAlpha >= strokeAlpha ? acG : fgG;
                    byte bCh = useAccent && innerAlpha >= strokeAlpha ? acB : fgB;
                    byte aByte = (byte)Math.Clamp((int)(a * 255f), 0, 255);

                    uint pr = (uint)((rCh * aByte) / 255);
                    uint pg = (uint)((gCh * aByte) / 255);
                    uint pb = (uint)((bCh * aByte) / 255);
                    pixels[y * size + x] = ((uint)aByte << 24) | (pr << 16) | (pg << 8) | pb;
                }
            }

            var iconInfo = new HostNativeMethods.ICONINFO
            {
                fIcon = true,
                hbmColor = hBitmap,
                hbmMask = hMask,
            };

            return HostNativeMethods.CreateIconIndirect(ref iconInfo);
        }
        finally
        {
            HostNativeMethods.DeleteObject(hBitmap);
            if (hMask != 0) HostNativeMethods.DeleteObject(hMask);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_keepAwake is not null)
        {
            _keepAwake.StateChanged -= OnKeepAwakeStateChanged;
            _keepAwake.TooltipRefreshRequested -= OnKeepAwakeTooltipRefreshRequested;
        }
        if (_supervisor is not null) _supervisor.StatusChanged -= OnWorkerStatusChanged;
        if (_updates is not null) _updates.StateChanged -= OnUpdateStateChanged;

        if (_sessionNotificationRegistered && _hwnd != 0)
        {
            HostNativeMethods.WTSUnRegisterSessionNotification(_hwnd);
            _sessionNotificationRegistered = false;
        }

        if (_iconAdded && _hwnd != 0)
        {
            var nid = new HostNativeMethods.NOTIFYICONDATAW
            {
                cbSize = (uint)Marshal.SizeOf<HostNativeMethods.NOTIFYICONDATAW>(),
                hWnd = _hwnd,
                uID = TrayIconId,
            };
            HostNativeMethods.Shell_NotifyIconW(HostNativeMethods.NIM_DELETE, ref nid);
            _iconAdded = false;
        }

        if (_hIcon != 0)
        {
            HostNativeMethods.DestroyIcon(_hIcon);
            _hIcon = 0;
        }

        if (_hwnd != 0)
        {
            HostNativeMethods.DestroyWindow(_hwnd);
            _hwnd = 0;
        }
    }
}
