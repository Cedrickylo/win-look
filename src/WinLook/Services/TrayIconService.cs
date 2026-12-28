using System.Runtime.InteropServices;
using Microsoft.Win32;
using WinLook.Interop;
using WinLook.Models;

namespace WinLook.Services;

/// <summary>
/// Pure Win32 Shell_NotifyIconW system tray icon with native Windows 11 dark/light popup menu.
/// Zero third-party tray library overhead and automatic TaskbarCreated recovery.
/// </summary>
public sealed unsafe class TrayIconService : IDisposable
{
    private const uint TrayCallbackMessage = NativeMethods.WM_APP + 100;
    private const uint TrayIconId = 1;
    private const string WindowClassName = "WinLook_TrayMessageWindow_v1";

    // Menu command IDs
    private const uint CmdKeepAwakeOff = 1001;
    private const uint CmdKeepAwakeSystem = 1002;
    private const uint CmdKeepAwakeDisplay = 1003;

    private const uint CmdPresetIndefinite = 1101;
    private const uint CmdPreset30m = 1102;
    private const uint CmdPreset1h = 1103;
    private const uint CmdPreset2h = 1104;

    private const uint CmdToggleQuickPreview = 1201;
    private const uint CmdToggleAlwaysOnTop = 1202;
    private const uint CmdToggleCloseOnFocusLost = 1203;
    private const uint CmdToggleAutoPlayMedia = 1204;
    private const uint CmdToggleAutoResizeToContent = 1206;
    private const uint CmdToggleStartup = 1205;
    private const uint CmdExit = 1999;

    private readonly KeepAwakeService _keepAwake;
    private readonly StartupService _startup;
    private readonly Func<bool> _getQuickPreviewEnabled;
    private readonly Action<bool> _setQuickPreviewEnabled;
    private readonly Func<bool> _getAlwaysOnTop;
    private readonly Action<bool> _setAlwaysOnTop;
    private readonly Func<bool> _getCloseOnFocusLost;
    private readonly Action<bool> _setCloseOnFocusLost;
    private readonly Func<bool> _getAutoPlayMedia;
    private readonly Action<bool> _setAutoPlayMedia;
    private readonly Func<bool> _getAutoResizeToContent;
    private readonly Action<bool> _setAutoResizeToContent;
    private readonly Action _onExitRequested;

    private readonly NativeMethods.WndProc _wndProcDelegate;
    private readonly uint _taskbarCreatedMsg;

    private nint _hwnd;
    private nint _hIcon;
    private bool _iconAdded;
    private bool _disposed;

    public event EventHandler? SystemAppearanceChanged;

    public TrayIconService(
        KeepAwakeService keepAwake,
        StartupService startup,
        Func<bool> getQuickPreviewEnabled,
        Action<bool> setQuickPreviewEnabled,
        Func<bool> getAlwaysOnTop,
        Action<bool> setAlwaysOnTop,
        Func<bool> getCloseOnFocusLost,
        Action<bool> setCloseOnFocusLost,
        Func<bool> getAutoPlayMedia,
        Action<bool> setAutoPlayMedia,
        Func<bool> getAutoResizeToContent,
        Action<bool> setAutoResizeToContent,
        Action onExitRequested)
    {
        _keepAwake = keepAwake;
        _startup = startup;
        _getQuickPreviewEnabled = getQuickPreviewEnabled;
        _setQuickPreviewEnabled = setQuickPreviewEnabled;
        _getAlwaysOnTop = getAlwaysOnTop;
        _setAlwaysOnTop = setAlwaysOnTop;
        _getCloseOnFocusLost = getCloseOnFocusLost;
        _setCloseOnFocusLost = setCloseOnFocusLost;
        _getAutoPlayMedia = getAutoPlayMedia;
        _setAutoPlayMedia = setAutoPlayMedia;
        _getAutoResizeToContent = getAutoResizeToContent;
        _setAutoResizeToContent = setAutoResizeToContent;
        _onExitRequested = onExitRequested;

        _wndProcDelegate = WndProc;
        _taskbarCreatedMsg = NativeMethods.RegisterWindowMessageW("TaskbarCreated");

        SyncSystemMenuTheme();
        CreateMessageWindow();
        AddOrUpdateTrayIcon();

        _keepAwake.StateChanged += OnKeepAwakeStateChanged;
    }

    private static void SyncSystemMenuTheme()
    {
        try
        {
            bool isLightSystem = IsLightTaskbarTheme();
            NativeMethods.SetPreferredAppMode(isLightSystem
                ? NativeMethods.PreferredAppMode.ForceLight
                : NativeMethods.PreferredAppMode.ForceDark);
            NativeMethods.FlushMenuThemes();
        }
        catch
        {
            // Ignore on builds where uxtheme ordinals differ.
        }
    }

    private void CreateMessageWindow()
    {
        var hInstance = NativeMethods.GetModuleHandleW(null);
        var wc = new NativeMethods.WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
            hInstance = hInstance,
            lpszClassName = WindowClassName,
        };

        NativeMethods.RegisterClassExW(ref wc);

        // Top-level invisible window (not HWND_MESSAGE) so it receives TaskbarCreated and WM_SETTINGCHANGE broadcasts.
        _hwnd = NativeMethods.CreateWindowExW(
            0,
            WindowClassName,
            "WinLook Tray Host",
            NativeMethods.WS_OVERLAPPED,
            0, 0, 0, 0,
            0,
            0,
            hInstance,
            0);
    }

    private void OnKeepAwakeStateChanged(object? sender, KeepAwakeState state)
    {
        if (!_disposed)
        {
            AddOrUpdateTrayIcon();
        }
    }

    public void RefreshVisuals()
    {
        if (!_disposed)
        {
            AddOrUpdateTrayIcon();
        }
    }

    private void AddOrUpdateTrayIcon()
    {
        if (_hwnd == 0) return;

        var state = _keepAwake.CurrentState;
        bool isLightTaskbar = IsLightTaskbarTheme();

        nint newIcon = CreateTrayIconHandle(isLightTaskbar, state.IsActive, state.Mode == KeepAwakeMode.KeepDisplayAwake);
        nint oldIcon = _hIcon;
        _hIcon = newIcon;

        string previewStatus = _getQuickPreviewEnabled() ? "Quick Preview: On" : "Quick Preview: Off";
        string tooltip = $"WinLook\n{state.ToTooltipSuffix()}\n{previewStatus}";
        if (tooltip.Length >= 127)
        {
            tooltip = tooltip[..127];
        }

        var nid = new NativeMethods.NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.NOTIFYICONDATAW>(),
            hWnd = _hwnd,
            uID = TrayIconId,
            uFlags = NativeMethods.NIF_MESSAGE | NativeMethods.NIF_ICON | NativeMethods.NIF_TIP | NativeMethods.NIF_SHOWTIP,
            uCallbackMessage = TrayCallbackMessage,
            hIcon = _hIcon,
            szTip = tooltip,
        };

        if (!_iconAdded)
        {
            if (NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_ADD, ref nid))
            {
                _iconAdded = true;
                nid.uTimeoutOrVersion = NativeMethods.NOTIFYICON_VERSION_4;
                NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_SETVERSION, ref nid);
            }
        }
        else
        {
            NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_MODIFY, ref nid);
        }

        if (oldIcon != 0)
        {
            NativeMethods.DestroyIcon(oldIcon);
        }
    }

    private nint WndProc(nint hWnd, uint msg, nint wParam, nint lParam)
    {
        if (msg == TrayCallbackMessage)
        {
            // With NOTIFYICON_VERSION_4, the event ID is in the low word of lParam.
            uint evt = (uint)(lParam.ToInt64() & 0xFFFF);
            if (evt is NativeMethods.WM_RBUTTONUP or NativeMethods.WM_CONTEXTMENU)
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
        else if (msg is NativeMethods.WM_SETTINGCHANGE or NativeMethods.WM_THEMECHANGED or NativeMethods.WM_DWMCOLORIZATIONCOLORCHANGED)
        {
            SyncSystemMenuTheme();
            AddOrUpdateTrayIcon();
            SystemAppearanceChanged?.Invoke(this, EventArgs.Empty);
        }
        else if (msg == NativeMethods.WM_QUERYENDSESSION)
        {
            return 1;
        }
        else if (msg == NativeMethods.WM_CLOSE || (msg == NativeMethods.WM_ENDSESSION && wParam != 0))
        {
            _onExitRequested();
            return 0;
        }

        return NativeMethods.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private void ShowContextMenu()
    {
        if (_hwnd == 0) return;

        // Re-sync menu light/dark theme right before display so changes in Windows Settings reflect immediately.
        SyncSystemMenuTheme();

        var state = _keepAwake.CurrentState;
        bool quickPreviewOn = _getQuickPreviewEnabled();
        bool alwaysOnTopOn = _getAlwaysOnTop();
        bool closeOnFocusLostOn = _getCloseOnFocusLost();
        bool autoPlayMediaOn = _getAutoPlayMedia();
        bool autoResizeOn = _getAutoResizeToContent();
        bool startupOn = _startup.IsEnabled();

        nint hMenu = NativeMethods.CreatePopupMenu();
        nint hKeepAwakeMenu = NativeMethods.CreatePopupMenu();
        nint hPreviewOptionsMenu = NativeMethods.CreatePopupMenu();
        if (hMenu == 0 || hKeepAwakeMenu == 0 || hPreviewOptionsMenu == 0)
        {
            if (hMenu != 0) NativeMethods.DestroyMenu(hMenu);
            if (hKeepAwakeMenu != 0) NativeMethods.DestroyMenu(hKeepAwakeMenu);
            if (hPreviewOptionsMenu != 0) NativeMethods.DestroyMenu(hPreviewOptionsMenu);
            return;
        }

        try
        {
            // Keep Awake submenu (modes + duration presets)
            NativeMethods.AppendMenuW(hKeepAwakeMenu, NativeMethods.MF_STRING, CmdKeepAwakeOff, "Off");
            NativeMethods.AppendMenuW(hKeepAwakeMenu, NativeMethods.MF_STRING, CmdKeepAwakeSystem, "Keep System Awake");
            NativeMethods.AppendMenuW(hKeepAwakeMenu, NativeMethods.MF_STRING, CmdKeepAwakeDisplay, "Keep Display Awake");

            uint activeModeCmd = state.Mode switch
            {
                KeepAwakeMode.KeepSystemAwake => CmdKeepAwakeSystem,
                KeepAwakeMode.KeepDisplayAwake => CmdKeepAwakeDisplay,
                _ => CmdKeepAwakeOff,
            };
            NativeMethods.CheckMenuRadioItem(hKeepAwakeMenu, CmdKeepAwakeOff, CmdKeepAwakeDisplay, activeModeCmd, NativeMethods.MF_BYCOMMAND);

            NativeMethods.AppendMenuW(hKeepAwakeMenu, NativeMethods.MF_SEPARATOR, 0, null);

            NativeMethods.AppendMenuW(hKeepAwakeMenu, NativeMethods.MF_STRING, CmdPresetIndefinite, "Duration: Indefinite");
            NativeMethods.AppendMenuW(hKeepAwakeMenu, NativeMethods.MF_STRING, CmdPreset30m, "Duration: 30 minutes");
            NativeMethods.AppendMenuW(hKeepAwakeMenu, NativeMethods.MF_STRING, CmdPreset1h, "Duration: 1 hour");
            NativeMethods.AppendMenuW(hKeepAwakeMenu, NativeMethods.MF_STRING, CmdPreset2h, "Duration: 2 hours");

            uint activePresetCmd = state.Preset switch
            {
                KeepAwakePreset.Minutes30 => CmdPreset30m,
                KeepAwakePreset.Hours1 => CmdPreset1h,
                KeepAwakePreset.Hours2 => CmdPreset2h,
                _ => CmdPresetIndefinite,
            };
            NativeMethods.CheckMenuRadioItem(hKeepAwakeMenu, CmdPresetIndefinite, CmdPreset2h, activePresetCmd, NativeMethods.MF_BYCOMMAND);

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

            // Preview Options submenu
            uint onTopFlags = NativeMethods.MF_STRING | (alwaysOnTopOn ? NativeMethods.MF_CHECKED : NativeMethods.MF_UNCHECKED);
            NativeMethods.AppendMenuW(hPreviewOptionsMenu, onTopFlags, CmdToggleAlwaysOnTop, "Keep Preview Always on Top");

            uint focusLostFlags = NativeMethods.MF_STRING | (closeOnFocusLostOn ? NativeMethods.MF_CHECKED : NativeMethods.MF_UNCHECKED);
            NativeMethods.AppendMenuW(hPreviewOptionsMenu, focusLostFlags, CmdToggleCloseOnFocusLost, "Close When Focus Lost");

            uint autoPlayFlags = NativeMethods.MF_STRING | (autoPlayMediaOn ? NativeMethods.MF_CHECKED : NativeMethods.MF_UNCHECKED);
            NativeMethods.AppendMenuW(hPreviewOptionsMenu, autoPlayFlags, CmdToggleAutoPlayMedia, "Auto-Play Media");

            uint autoResizeFlags = NativeMethods.MF_STRING | (autoResizeOn ? NativeMethods.MF_CHECKED : NativeMethods.MF_UNCHECKED);
            NativeMethods.AppendMenuW(hPreviewOptionsMenu, autoResizeFlags, CmdToggleAutoResizeToContent, "Auto-Resize Window to Content");

            // Main tray menu (compact)
            uint previewFlags = NativeMethods.MF_STRING | (quickPreviewOn ? NativeMethods.MF_CHECKED : NativeMethods.MF_UNCHECKED);
            NativeMethods.AppendMenuW(hMenu, previewFlags, CmdToggleQuickPreview, "Spacebar Quick Preview");
            NativeMethods.AppendMenuW(hMenu, NativeMethods.MF_POPUP, (nuint)hKeepAwakeMenu, keepAwakeLabel);
            NativeMethods.AppendMenuW(hMenu, NativeMethods.MF_POPUP, (nuint)hPreviewOptionsMenu, "Preview Options");

            uint startupFlags = NativeMethods.MF_STRING | (startupOn ? NativeMethods.MF_CHECKED : NativeMethods.MF_UNCHECKED);
            NativeMethods.AppendMenuW(hMenu, startupFlags, CmdToggleStartup, "Run on Startup");

            NativeMethods.AppendMenuW(hMenu, NativeMethods.MF_SEPARATOR, 0, null);
            NativeMethods.AppendMenuW(hMenu, NativeMethods.MF_STRING, CmdExit, "Exit");

            NativeMethods.GetCursorPos(out var pt);
            NativeMethods.SetForegroundWindow(_hwnd);

            uint selected = NativeMethods.TrackPopupMenuEx(
                hMenu,
                NativeMethods.TPM_LEFTALIGN | NativeMethods.TPM_RIGHTBUTTON | NativeMethods.TPM_RETURNCMD | NativeMethods.TPM_NONOTIFY,
                pt.X,
                pt.Y,
                _hwnd,
                0);

            // Required per Win32 TrackPopupMenu docs so menu closes cleanly.
            NativeMethods.PostMessageW(_hwnd, 0, 0, 0);

            HandleMenuCommand(selected, quickPreviewOn, alwaysOnTopOn, closeOnFocusLostOn, autoPlayMediaOn, autoResizeOn, startupOn);
        }
        finally
        {
            // Destroying hMenu also destroys its child submenus.
            NativeMethods.DestroyMenu(hMenu);
        }
    }

    private void HandleMenuCommand(uint cmd, bool quickPreviewOn, bool alwaysOnTopOn, bool closeOnFocusLostOn, bool autoPlayMediaOn, bool autoResizeOn, bool startupOn)
    {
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
                _setQuickPreviewEnabled(!quickPreviewOn);
                AddOrUpdateTrayIcon();
                break;
            case CmdToggleAlwaysOnTop:
                _setAlwaysOnTop(!alwaysOnTopOn);
                break;
            case CmdToggleCloseOnFocusLost:
                _setCloseOnFocusLost(!closeOnFocusLostOn);
                break;
            case CmdToggleAutoPlayMedia:
                _setAutoPlayMedia(!autoPlayMediaOn);
                break;
            case CmdToggleAutoResizeToContent:
                _setAutoResizeToContent(!autoResizeOn);
                break;
            case CmdToggleStartup:
                _startup.SetEnabled(!startupOn);
                break;
            case CmdExit:
                _onExitRequested();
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

    /// <summary>
    /// Draws a clean 32x32 monochrome Fluent-style icon (rounded square frame + lens/eye center;
    /// filled inner dot when Keep Awake is active, bright accent dot for Display Awake).
    /// Zero external .ico asset dependency.
    /// </summary>
    private static nint CreateTrayIconHandle(bool isLightTaskbar, bool keepAwakeActive, bool displayAwake)
    {
        const int size = 32;
        var bmi = new NativeMethods.BITMAPINFO
        {
            bmiHeader = new NativeMethods.BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
                biWidth = size,
                biHeight = -size, // top-down
                biPlanes = 1,
                biBitCount = 32,
                biCompression = NativeMethods.BI_RGB,
            }
        };

        nint hBitmap = NativeMethods.CreateDIBSection(0, ref bmi, NativeMethods.DIB_RGB_COLORS, out nint bits, 0, 0);
        if (hBitmap == 0 || bits == 0) return 0;

        nint hMask = NativeMethods.CreateBitmap(size, size, 1, 1, 0);
        try
        {
            uint* pixels = (uint*)bits;
            // Foreground stroke color: crisp dark ink on light taskbar, crisp white on dark taskbar.
            byte fgR = isLightTaskbar ? (byte)28 : (byte)245;
            byte fgG = isLightTaskbar ? (byte)28 : (byte)245;
            byte fgB = isLightTaskbar ? (byte)28 : (byte)245;

            // Subtle Windows 11 Fluent blue accent when Keep Awake is active.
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

                    // Signed distance to a rounded square (half-size 11.5, corner radius 4.5)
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

                    // Inner ring / pupil (center lens)
                    float r = MathF.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy));
                    float innerAlpha = 0f;
                    bool useAccent = false;

                    if (keepAwakeActive)
                    {
                        // Solid center indicator dot when Keep Awake is active
                        float dotDist = r - 4.2f;
                        if (dotDist < 0.8f)
                        {
                            innerAlpha = Math.Clamp(0.8f - dotDist, 0f, 1f);
                            useAccent = true;
                        }
                    }
                    else
                    {
                        // Clean hollow ring when Keep Awake is off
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

                    // Premultiplied BGRA
                    uint pr = (uint)((rCh * aByte) / 255);
                    uint pg = (uint)((gCh * aByte) / 255);
                    uint pb = (uint)((bCh * aByte) / 255);
                    pixels[y * size + x] = ((uint)aByte << 24) | (pr << 16) | (pg << 8) | pb;
                }
            }

            var iconInfo = new NativeMethods.ICONINFO
            {
                fIcon = true,
                hbmColor = hBitmap,
                hbmMask = hMask,
            };

            return NativeMethods.CreateIconIndirect(ref iconInfo);
        }
        finally
        {
            NativeMethods.DeleteObject(hBitmap);
            if (hMask != 0) NativeMethods.DeleteObject(hMask);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _keepAwake.StateChanged -= OnKeepAwakeStateChanged;

        if (_iconAdded && _hwnd != 0)
        {
            var nid = new NativeMethods.NOTIFYICONDATAW
            {
                cbSize = (uint)Marshal.SizeOf<NativeMethods.NOTIFYICONDATAW>(),
                hWnd = _hwnd,
                uID = TrayIconId,
            };
            NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_DELETE, ref nid);
            _iconAdded = false;
        }

        if (_hIcon != 0)
        {
            NativeMethods.DestroyIcon(_hIcon);
            _hIcon = 0;
        }

        if (_hwnd != 0)
        {
            NativeMethods.DestroyWindow(_hwnd);
            _hwnd = 0;
        }
    }
}
