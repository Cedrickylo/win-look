using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using Microsoft.Win32;
using WinLook.Interop;
using WinLook.Services;

namespace WinLook.Previewers;

/// <summary>
/// Hosts native Windows Shell IPreviewHandler (e.g. Microsoft Word, Excel, PowerPoint previewers)
/// inside a framed, rounded-corner owned popup aligned inside PreviewWindow's inset viewport,
/// with transient COM retry, exact PowerPoint scrollbar clamping, and immediate teardown on close/switch.
/// </summary>
internal sealed class ShellPreviewHandlerHost : IDisposable
{
    private const string PreviewHandlerIidString = "{8895b1c6-b41f-4c1c-a562-0d564250836f}";
    private const string HostClassName = "WinLook_PreviewHandlerHost_v1";

    private const int RPC_E_CALL_REJECTED = unchecked((int)0x80010001);
    private const int RPC_E_SERVERCALL_RETRYLATER = unchecked((int)0x8001010A);
    private const int CO_E_SERVER_EXEC_FAILURE = unchecked((int)0x80080005);

    private static bool s_classRegistered;
    private static readonly NativeMethods.WndProc s_wndProc = HostWndProc;

    private nint _ownerHwnd;
    private nint _hostHwnd;
    private IPreviewHandler? _handler;
    private IStream? _comStream;
    private IShellItem? _shellItem;
    private int _lastWidth;
    private int _lastHeight;

    // Scoped low-level mouse wheel clamp active ONLY while hosting PowerPoint IPreviewHandler.
    // Queries PowerPoint's live NUIScrollbar via GetScrollInfo(SB_CTL) for exact, zero-drift
    // slide bounds so scrolling stops precisely at Slide 1 and the last slide without wrapping.
    private readonly NativeMethods.LowLevelMouseProc _mouseWheelProc;
    private nint _mouseHookHandle;
    private nint _pptScrollbarHwnd;
    private bool _isPowerPointHost;
    private bool _touchSwipeTracking;
    private NativeMethods.POINT _touchSwipeStart;

    public bool IsActive => _handler is not null && _hostHwnd != 0;
    public nint HostHwnd => _hostHwnd;
    public int LastErrorHResult { get; private set; }

    public ShellPreviewHandlerHost()
    {
        _mouseWheelProc = MouseWheelHookCallback;
    }

    public static bool HasPreviewHandler(string extension) => TryGetPreviewHandlerClsid(extension, out _);

    public static bool HasMarkOfTheWeb(string filePath)
    {
        try
        {
            return File.Exists(filePath + ":Zone.Identifier");
        }
        catch
        {
            return false;
        }
    }

    public static unsafe bool TryGetPreviewHandlerClsid(string extension, out Guid clsid)
    {
        clsid = Guid.Empty;
        if (string.IsNullOrWhiteSpace(extension)) return false;

        uint length = 64;
        Span<char> buffer = stackalloc char[64];
        fixed (char* ptr = buffer)
        {
            int hr = NativeMethods.AssocQueryStringW(
                NativeMethods.ASSOCF_NONE,
                NativeMethods.ASSOCSTR_SHELLEXTENSION,
                extension,
                PreviewHandlerIidString,
                ptr,
                ref length);

            if (hr == 0 && length > 1)
            {
                string guidStr = new string(buffer[..(int)(length - 1)]).Trim();
                if (Guid.TryParse(guidStr, out clsid))
                {
                    return true;
                }
            }
        }

        try
        {
            using var extKey = Registry.ClassesRoot.OpenSubKey($@"{extension}\ShellEx\{PreviewHandlerIidString}");
            if (extKey?.GetValue(null) is string s1 && Guid.TryParse(s1.Trim(), out clsid))
            {
                return true;
            }

            using var rootExt = Registry.ClassesRoot.OpenSubKey(extension);
            if (rootExt?.GetValue(null) is string progId && !string.IsNullOrWhiteSpace(progId))
            {
                using var progKey = Registry.ClassesRoot.OpenSubKey($@"{progId}\ShellEx\{PreviewHandlerIidString}");
                if (progKey?.GetValue(null) is string s2 && Guid.TryParse(s2.Trim(), out clsid))
                {
                    return true;
                }
            }
        }
        catch
        {
            // Ignore registry read failures.
        }

        return false;
    }

    /// <summary>
    /// Attaches a registered Shell IPreviewHandler with one automatic retry for transient
    /// out-of-process COM busy errors (common when switching rapidly between Office documents).
    /// Must be called on the UI STA thread.
    /// </summary>
    public async Task<bool> TryAttachAsync(
        nint ownerHwnd,
        string filePath,
        Func<NativeMethods.RECT> getScreenBounds,
        bool isTopMost,
        bool isDarkTheme,
        CancellationToken ct)
    {
        bool hasMotw = HasMarkOfTheWeb(filePath);

        for (int attempt = 0; attempt < 2; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            var bounds = getScreenBounds();
            if (TryAttachCore(ownerHwnd, filePath, bounds, isTopMost, isDarkTheme, out int failHr))
            {
                return true;
            }

            LastErrorHResult = failHr;

            // Do not waste time retrying if Windows Protected View blocked a Mark-of-the-Web file.
            if (hasMotw && failHr == unchecked((int)0x80004005))
            {
                return false;
            }

            // Retry once if the out-of-process Office COM server was transiently busy tearing down a prior preview.
            if (attempt == 0 && (failHr is RPC_E_CALL_REJECTED or RPC_E_SERVERCALL_RETRYLATER or CO_E_SERVER_EXEC_FAILURE or unchecked((int)0x80004005)))
            {
                await Task.Delay(220, ct);
                continue;
            }

            return false;
        }

        return false;
    }

    private unsafe bool TryAttachCore(
        nint ownerHwnd,
        string filePath,
        NativeMethods.RECT screenBounds,
        bool isTopMost,
        bool isDarkTheme,
        out int failHr)
    {
        failHr = 0;
        Unload();

        string ext = Path.GetExtension(filePath);
        if (!TryGetPreviewHandlerClsid(ext, out var clsid))
        {
            return false;
        }

        object? comObj = null;
        try
        {
            int hr = NativeMethods.CoCreateInstance(
                clsid,
                0,
                NativeMethods.CLSCTX_LOCAL_SERVER | NativeMethods.CLSCTX_INPROC_SERVER,
                ShellGuids.IID_IUnknown,
                out comObj);

            if (hr < 0 || comObj is not IPreviewHandler handler)
            {
                failHr = hr;
                SafeReleaseCom(comObj);
                return false;
            }

            if (!InitializeHandler(comObj, filePath, out int initHr))
            {
                failHr = initHr;
                SafeReleaseCom(comObj);
                ReleaseInitObjects();
                return false;
            }

            EnsureHostWindowClassRegistered();

            int width = Math.Max(100, screenBounds.Width);
            int height = Math.Max(100, screenBounds.Height);

            _ownerHwnd = ownerHwnd;
            _hostHwnd = NativeMethods.CreateWindowExW(
                NativeMethods.WS_EX_TOOLWINDOW,
                HostClassName,
                string.Empty,
                NativeMethods.WS_POPUP | NativeMethods.WS_CLIPCHILDREN | NativeMethods.WS_CLIPSIBLINGS,
                screenBounds.Left,
                screenBounds.Top,
                width,
                height,
                ownerHwnd,
                0,
                NativeMethods.GetModuleHandleW(null),
                0);

            if (_hostHwnd == 0)
            {
                SafeReleaseCom(comObj);
                ReleaseInitObjects();
                return false;
            }

            int cornerPref = NativeMethods.DWMWCP_ROUNDSMALL;
            NativeMethods.DwmSetWindowAttribute(_hostHwnd, NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE, &cornerPref, sizeof(int));
            int darkAttr = isDarkTheme ? 1 : 0;
            NativeMethods.DwmSetWindowAttribute(_hostHwnd, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, &darkAttr, sizeof(int));
            NativeMethods.SetWindowTheme(_hostHwnd, isDarkTheme ? "DarkMode_Explorer" : "Explorer", null);

            if (comObj is IPreviewHandlerVisuals visuals)
            {
                uint bgColor = isDarkTheme ? 0x00202020u : 0x00FFFFFFu;
                uint textColor = isDarkTheme ? 0x00FFFFFFu : 0x001A1A1Au;
                try
                {
                    visuals.SetBackgroundColor(bgColor);
                    visuals.SetTextColor(textColor);
                }
                catch
                {
                    // Optional interface.
                }
            }

            var localRect = new NativeMethods.RECT
            {
                Left = 0,
                Top = 0,
                Right = width,
                Bottom = height,
            };

            int setWinHr = handler.SetWindow(_hostHwnd, localRect);
            if (setWinHr < 0)
            {
                failHr = setWinHr;
                try { handler.Unload(); } catch { }
                SafeReleaseCom(comObj);
                ReleaseInitObjects();
                NativeMethods.DestroyWindow(_hostHwnd);
                _hostHwnd = 0;
                return false;
            }

            NativeMethods.ShowWindow(_hostHwnd, NativeMethods.SW_SHOWNOACTIVATE);
            NativeMethods.SetWindowPos(
                _hostHwnd,
                isTopMost ? NativeMethods.HWND_TOPMOST : NativeMethods.HWND_TOP,
                screenBounds.Left,
                screenBounds.Top,
                width,
                height,
                NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);

            VirtualDesktopPinService.SetPinnedOnAllDesktops(_hostHwnd, isTopMost);

            int previewHr = handler.DoPreview();
            if (previewHr < 0)
            {
                failHr = previewHr;
                try { handler.Unload(); } catch { }
                SafeReleaseCom(comObj);
                ReleaseInitObjects();
                NativeMethods.DestroyWindow(_hostHwnd);
                _hostHwnd = 0;
                return false;
            }

            try { handler.SetRect(localRect); } catch { }

            _handler = handler;
            _lastWidth = width;
            _lastHeight = height;

            ApplyChildScrollbarThemes(isDarkTheme);

            if (ext.Equals(".pptx", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".ppt", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".pptm", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".ppsx", StringComparison.OrdinalIgnoreCase))
            {
                _isPowerPointHost = true;
                _pptScrollbarHwnd = 0;
                InstallMouseWheelClampHook();
            }

            return true;
        }
        catch (COMException comEx)
        {
            failHr = comEx.HResult;
            Unload();
            SafeReleaseCom(comObj);
            return false;
        }
        catch
        {
            failHr = unchecked((int)0x80004005);
            Unload();
            SafeReleaseCom(comObj);
            return false;
        }
    }

    public bool ContainsWindow(nint hwnd)
    {
        // Note: check _hostHwnd != 0 even while DoPreview() is still initializing (_handler not yet assigned)
        // so CloseOnFocusLost never prematurely closes during Excel/PowerPoint startup.
        if (_hostHwnd == 0 || hwnd == 0) return false;
        if (hwnd == _hostHwnd || NativeMethods.IsChild(_hostHwnd, hwnd)) return true;

        nint root = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);
        return root == _hostHwnd || (root != 0 && NativeMethods.IsChild(_hostHwnd, root));
    }

    private bool InitializeHandler(object comObj, string filePath, out int lastHr)
    {
        lastHr = 0;

        if (comObj is IInitializeWithFile initFile)
        {
            lastHr = initFile.Initialize(filePath, NativeMethods.STGM_READ);
            if (lastHr >= 0)
            {
                return true;
            }
        }

        if (comObj is IInitializeWithStream initStream)
        {
            int stHr = NativeMethods.SHCreateStreamOnFileEx(
                filePath,
                NativeMethods.STGM_READ | NativeMethods.STGM_SHARE_DENY_NONE,
                0,
                fCreate: false,
                0,
                out IStream stream);
            if (stHr >= 0)
            {
                _comStream = stream;
                lastHr = initStream.Initialize(stream, NativeMethods.STGM_READ);
                if (lastHr >= 0)
                {
                    return true;
                }
                SafeReleaseCom(_comStream);
                _comStream = null;
            }
            else
            {
                lastHr = stHr;
            }
        }

        if (comObj is IInitializeWithItem initItem)
        {
            int itemHr = NativeMethods.SHCreateItemFromParsingName(filePath, 0, ShellGuids.IID_IShellItem, out object? itemObj);
            if (itemHr >= 0 && itemObj is IShellItem shellItem)
            {
                _shellItem = shellItem;
                lastHr = initItem.Initialize(shellItem, NativeMethods.STGM_READ);
                if (lastHr >= 0)
                {
                    return true;
                }
                SafeReleaseCom(_shellItem);
                _shellItem = null;
            }
            else
            {
                lastHr = itemHr;
            }
        }

        return false;
    }

    public void UpdateBounds(NativeMethods.RECT screenBounds, bool isTopMost)
    {
        if (!IsActive || _hostHwnd == 0 || _handler is null) return;

        int width = Math.Max(1, screenBounds.Width);
        int height = Math.Max(1, screenBounds.Height);
        bool sizeChanged = width != _lastWidth || height != _lastHeight;

        NativeMethods.SetWindowPos(
            _hostHwnd,
            isTopMost ? NativeMethods.HWND_TOPMOST : NativeMethods.HWND_TOP,
            screenBounds.Left,
            screenBounds.Top,
            width,
            height,
            NativeMethods.SWP_NOACTIVATE | (sizeChanged ? 0u : NativeMethods.SWP_NOSIZE));

        // Only invoke out-of-process COM SetRect when dimensions actually changed;
        // avoids RPC re-entrancy crashes in EXCEL.EXE during moves/focus transitions.
        if (sizeChanged)
        {
            _lastWidth = width;
            _lastHeight = height;
            var localRect = new NativeMethods.RECT { Left = 0, Top = 0, Right = width, Bottom = height };
            try
            {
                _handler.SetRect(localRect);
            }
            catch
            {
                // Ignore transient resize errors from out-of-proc Office handlers.
            }
        }
    }

    public void SetTopMost(bool isTopMost)
    {
        if (!IsActive || _hostHwnd == 0) return;

        NativeMethods.SetWindowPos(
            _hostHwnd,
            isTopMost ? NativeMethods.HWND_TOPMOST : NativeMethods.HWND_NOTOPMOST,
            0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);

        VirtualDesktopPinService.SetPinnedOnAllDesktops(_hostHwnd, isTopMost);
    }

    public void ApplyTheme(bool isDarkTheme)
    {
        if (_hostHwnd == 0) return;
        ApplyHostThemeUnsafe(isDarkTheme);
        ApplyChildScrollbarThemes(isDarkTheme);
    }

    private unsafe void ApplyHostThemeUnsafe(bool isDarkTheme)
    {
        int darkAttr = isDarkTheme ? 1 : 0;
        NativeMethods.DwmSetWindowAttribute(_hostHwnd, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, &darkAttr, sizeof(int));
        NativeMethods.SetWindowTheme(_hostHwnd, isDarkTheme ? "DarkMode_Explorer" : "Explorer", null);
    }

    private void ApplyChildScrollbarThemes(bool isDarkTheme)
    {
        if (_hostHwnd == 0) return;
        string theme = isDarkTheme ? "DarkMode_Explorer" : "Explorer";
        NativeMethods.EnumChildWindows(_hostHwnd, (h, _) =>
        {
            string cls = NativeMethods.GetWindowClassName(h);
            if (cls.Contains("Scroll", StringComparison.OrdinalIgnoreCase))
            {
                NativeMethods.SetWindowTheme(h, theme, null);
            }
            return true;
        }, 0);
    }

    public void Unload()
    {
        UninstallMouseWheelClampHook();
        _isPowerPointHost = false;
        _pptScrollbarHwnd = 0;
        _touchSwipeTracking = false;
        _lastWidth = 0;
        _lastHeight = 0;

        if (_handler is not null)
        {
            try { _handler.Unload(); } catch { }
            SafeReleaseCom(_handler);
            _handler = null;
        }

        ReleaseInitObjects();

        if (_hostHwnd != 0)
        {
            NativeMethods.DestroyWindow(_hostHwnd);
            _hostHwnd = 0;
        }

        _ownerHwnd = 0;
    }

    private void ReleaseInitObjects()
    {
        if (_comStream is not null)
        {
            SafeReleaseCom(_comStream);
            _comStream = null;
        }

        if (_shellItem is not null)
        {
            SafeReleaseCom(_shellItem);
            _shellItem = null;
        }
    }

    private static void EnsureHostWindowClassRegistered()
    {
        if (s_classRegistered) return;

        var wc = new NativeMethods.WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(s_wndProc),
            hInstance = NativeMethods.GetModuleHandleW(null),
            lpszClassName = HostClassName,
        };

        NativeMethods.RegisterClassExW(ref wc);
        s_classRegistered = true;
    }

    private static nint HostWndProc(nint hWnd, uint msg, nint wParam, nint lParam)
    {
        return NativeMethods.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private void InstallMouseWheelClampHook()
    {
        if (_mouseHookHandle != 0) return;
        nint hMod = NativeMethods.GetModuleHandleW(null);
        _mouseHookHandle = NativeMethods.SetWindowsHookExW(NativeMethods.WH_MOUSE_LL, _mouseWheelProc, hMod, 0);
    }

    private void UninstallMouseWheelClampHook()
    {
        if (_mouseHookHandle == 0) return;
        NativeMethods.UnhookWindowsHookEx(_mouseHookHandle);
        _mouseHookHandle = 0;
    }

    private nint FindPowerPointScrollbarHwnd()
    {
        if (_pptScrollbarHwnd != 0 && NativeMethods.IsWindow(_pptScrollbarHwnd))
        {
            return _pptScrollbarHwnd;
        }

        if (_hostHwnd == 0) return 0;

        nint found = 0;
        NativeMethods.EnumChildWindows(_hostHwnd, (h, _) =>
        {
            if (NativeMethods.GetWindowClassName(h).Equals("NUIScrollbar", StringComparison.Ordinal))
            {
                found = h;
                return false;
            }
            return true;
        }, 0);

        _pptScrollbarHwnd = found;
        return found;
    }

    private unsafe nint MouseWheelHookCallback(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0 && _hostHwnd != 0 && _isPowerPointHost)
        {
            int msg = (int)wParam;
            var info = (NativeMethods.MSLLHOOKSTRUCT*)lParam;

            if (msg == NativeMethods.WM_MOUSEWHEEL)
            {
                nint targetHwnd = NativeMethods.WindowFromPoint(info->pt);
                if (targetHwnd != 0 && ContainsWindow(targetHwnd))
                {
                    if (TryGetPowerPointScrollState(out nint _, out int minPos, out int maxPos, out int curPos))
                    {
                        short wheelDelta = unchecked((short)((info->mouseData >> 16) & 0xFFFF));

                        // Stop strictly at real Slide 1 when scrolling up, and real Last Slide when scrolling down.
                        if (wheelDelta > 0 && curPos <= minPos) return 1;
                        if (wheelDelta < 0 && curPos >= maxPos) return 1;
                    }
                }
            }
            else if (msg == NativeMethods.WM_LBUTTONDOWN)
            {
                bool isTouch = ((uint)info->dwExtraInfo & NativeMethods.MI_WP_SIGNATURE_MASK) == NativeMethods.MI_WP_SIGNATURE;
                if (isTouch)
                {
                    nint targetHwnd = NativeMethods.WindowFromPoint(info->pt);
                    if (targetHwnd != 0 && ContainsWindow(targetHwnd))
                    {
                        _touchSwipeTracking = true;
                        _touchSwipeStart = info->pt;
                    }
                }
            }
            else if (msg == NativeMethods.WM_LBUTTONUP && _touchSwipeTracking)
            {
                _touchSwipeTracking = false;
                int dx = info->pt.X - _touchSwipeStart.X;
                int dy = info->pt.Y - _touchSwipeStart.Y;

                // Vertical touch swipe: swipe UP = next slide, swipe DOWN = previous slide (clamped at bounds).
                if (Math.Abs(dy) >= 45 && Math.Abs(dy) > Math.Abs(dx) * 1.25)
                {
                    if (TryGetPowerPointScrollState(out nint sbHwnd, out int minPos, out int maxPos, out int curPos))
                    {
                        nint slideChild = FindPowerPointSlideChildHwnd();
                        nint dispatchHwnd = slideChild != 0 ? slideChild : sbHwnd;

                        if (dy < 0 && curPos < maxPos)
                        {
                            // Swipe up -> next slide
                            nint wheelWParam = unchecked((nint)((short)-120 << 16));
                            NativeMethods.PostMessageW(dispatchHwnd, NativeMethods.WM_MOUSEWHEEL, wheelWParam, 0);
                        }
                        else if (dy > 0 && curPos > minPos)
                        {
                            // Swipe down -> previous slide
                            nint wheelWParam = (nint)(120 << 16);
                            NativeMethods.PostMessageW(dispatchHwnd, NativeMethods.WM_MOUSEWHEEL, wheelWParam, 0);
                        }
                    }
                }
            }
        }

        return NativeMethods.CallNextHookEx(_mouseHookHandle, nCode, wParam, lParam);
    }

    private bool TryGetPowerPointScrollState(out nint sbHwnd, out int minPos, out int lastPos, out int curPos)
    {
        minPos = lastPos = curPos = 0;
        sbHwnd = FindPowerPointScrollbarHwnd();
        if (sbHwnd == 0) return false;

        var si = new NativeMethods.SCROLLINFO
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.SCROLLINFO>(),
            fMask = NativeMethods.SIF_RANGE | NativeMethods.SIF_PAGE | NativeMethods.SIF_POS,
        };

        if (!NativeMethods.GetScrollInfo(sbHwnd, NativeMethods.SB_CTL, ref si) || si.nMax <= si.nMin)
        {
            return false;
        }

        minPos = si.nMin;
        lastPos = si.nPage > 0 ? Math.Max(si.nMin, si.nMax - (int)si.nPage + 1) : si.nMax;
        curPos = si.nPos;
        return true;
    }

    private nint FindPowerPointSlideChildHwnd()
    {
        if (_hostHwnd == 0) return 0;
        nint found = 0;
        NativeMethods.EnumChildWindows(_hostHwnd, (h, _) =>
        {
            if (NativeMethods.GetWindowClassName(h).Equals("childClass", StringComparison.Ordinal))
            {
                found = h;
                return false;
            }
            return true;
        }, 0);
        return found;
    }

    private static void SafeReleaseCom(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
        {
            try { Marshal.FinalReleaseComObject(obj); } catch { }
        }
    }

    public void Dispose() => Unload();
}
