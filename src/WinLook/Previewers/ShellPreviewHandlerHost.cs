using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using Microsoft.Win32;
using WinLook.Interop;

namespace WinLook.Previewers;

/// <summary>
/// Hosts native Windows Shell IPreviewHandler (e.g. Microsoft Word, Excel, PowerPoint previewers)
/// inside a framed, rounded-corner owned popup aligned inside PreviewWindow's inset viewport,
/// applying IPreviewHandlerVisuals for theme integration and tearing down immediately on close/switch.
/// </summary>
internal sealed unsafe class ShellPreviewHandlerHost : IDisposable
{
    private const string PreviewHandlerIidString = "{8895b1c6-b41f-4c1c-a562-0d564250836f}";
    private const string HostClassName = "WinLook_PreviewHandlerHost_v1";

    private static bool s_classRegistered;
    private static readonly NativeMethods.WndProc s_wndProc = HostWndProc;

    private nint _ownerHwnd;
    private nint _hostHwnd;
    private IPreviewHandler? _handler;
    private IStream? _comStream;
    private IShellItem? _shellItem;

    // Scoped low-level mouse wheel clamp active ONLY while hosting PowerPoint IPreviewHandler.
    // Queries PowerPoint's live NUIScrollbar via GetScrollInfo(SB_CTL) for exact, zero-drift
    // slide bounds so scrolling stops precisely at Slide 1 and the last slide without wrapping.
    private readonly NativeMethods.LowLevelMouseProc _mouseWheelProc;
    private nint _mouseHookHandle;
    private nint _pptScrollbarHwnd;
    private bool _isPowerPointHost;

    public bool IsActive => _handler is not null && _hostHwnd != 0;
    public nint HostHwnd => _hostHwnd;

    public ShellPreviewHandlerHost()
    {
        _mouseWheelProc = MouseWheelHookCallback;
    }

    public static bool HasPreviewHandler(string extension) => TryGetPreviewHandlerClsid(extension, out _);

    public static bool TryGetPreviewHandlerClsid(string extension, out Guid clsid)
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

    public bool TryAttach(
        nint ownerHwnd,
        string filePath,
        NativeMethods.RECT screenBounds,
        bool isTopMost,
        bool isDarkTheme)
    {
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
                SafeReleaseCom(comObj);
                return false;
            }

            if (!InitializeHandler(comObj, filePath))
            {
                SafeReleaseCom(comObj);
                ReleaseInitObjects();
                return false;
            }

            EnsureHostWindowClassRegistered();

            int width = Math.Max(1, screenBounds.Width);
            int height = Math.Max(1, screenBounds.Height);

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

            // Native Windows 11 subtle rounded corners & dark-mode hint on the hosted frame.
            int cornerPref = NativeMethods.DWMWCP_ROUNDSMALL;
            NativeMethods.DwmSetWindowAttribute(_hostHwnd, NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE, &cornerPref, sizeof(int));
            int darkAttr = isDarkTheme ? 1 : 0;
            NativeMethods.DwmSetWindowAttribute(_hostHwnd, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, &darkAttr, sizeof(int));

            // Apply Windows Shell IPreviewHandlerVisuals so compatible handlers match Light/Dark theme.
            if (comObj is IPreviewHandlerVisuals visuals)
            {
                // COLORREF is 0x00BBGGRR
                uint bgColor = isDarkTheme ? 0x00202020u : 0x00FFFFFFu;
                uint textColor = isDarkTheme ? 0x00FFFFFFu : 0x001A1A1Au;
                try
                {
                    visuals.SetBackgroundColor(bgColor);
                    visuals.SetTextColor(textColor);
                }
                catch
                {
                    // Optional interface; ignore if handler declines.
                }
            }

            var localRect = new NativeMethods.RECT
            {
                Left = 0,
                Top = 0,
                Right = width,
                Bottom = height,
            };

            if (handler.SetWindow(_hostHwnd, localRect) < 0)
            {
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

            if (handler.DoPreview() < 0)
            {
                try { handler.Unload(); } catch { }
                SafeReleaseCom(comObj);
                ReleaseInitObjects();
                NativeMethods.DestroyWindow(_hostHwnd);
                _hostHwnd = 0;
                return false;
            }

            try { handler.SetRect(localRect); } catch { }

            _handler = handler;

            if (ext.Equals(".pptx", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".ppt", StringComparison.OrdinalIgnoreCase))
            {
                _isPowerPointHost = true;
                _pptScrollbarHwnd = 0;
                InstallMouseWheelClampHook();
            }

            return true;
        }
        catch
        {
            Unload();
            SafeReleaseCom(comObj);
            return false;
        }
    }

    public bool ContainsWindow(nint hwnd)
    {
        if (!IsActive || _hostHwnd == 0 || hwnd == 0) return false;
        if (hwnd == _hostHwnd || NativeMethods.IsChild(_hostHwnd, hwnd)) return true;

        nint root = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);
        return root == _hostHwnd || (root != 0 && NativeMethods.IsChild(_hostHwnd, root));
    }

    private bool InitializeHandler(object comObj, string filePath)
    {
        if (comObj is IInitializeWithFile initFile)
        {
            if (initFile.Initialize(filePath, NativeMethods.STGM_READ) >= 0)
            {
                return true;
            }
        }

        if (comObj is IInitializeWithStream initStream)
        {
            if (NativeMethods.SHCreateStreamOnFileEx(
                filePath,
                NativeMethods.STGM_READ | NativeMethods.STGM_SHARE_DENY_NONE,
                0,
                fCreate: false,
                0,
                out IStream stream) >= 0)
            {
                _comStream = stream;
                if (initStream.Initialize(stream, NativeMethods.STGM_READ) >= 0)
                {
                    return true;
                }
                SafeReleaseCom(_comStream);
                _comStream = null;
            }
        }

        if (comObj is IInitializeWithItem initItem)
        {
            if (NativeMethods.SHCreateItemFromParsingName(filePath, 0, ShellGuids.IID_IShellItem, out object? itemObj) >= 0
                && itemObj is IShellItem shellItem)
            {
                _shellItem = shellItem;
                if (initItem.Initialize(shellItem, NativeMethods.STGM_READ) >= 0)
                {
                    return true;
                }
                SafeReleaseCom(_shellItem);
                _shellItem = null;
            }
        }

        return false;
    }

    public void UpdateBounds(NativeMethods.RECT screenBounds, bool isTopMost)
    {
        if (!IsActive || _hostHwnd == 0 || _handler is null) return;

        int width = Math.Max(1, screenBounds.Width);
        int height = Math.Max(1, screenBounds.Height);

        NativeMethods.SetWindowPos(
            _hostHwnd,
            isTopMost ? NativeMethods.HWND_TOPMOST : NativeMethods.HWND_TOP,
            screenBounds.Left,
            screenBounds.Top,
            width,
            height,
            NativeMethods.SWP_NOACTIVATE);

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

    public void SetTopMost(bool isTopMost)
    {
        if (!IsActive || _hostHwnd == 0) return;

        NativeMethods.SetWindowPos(
            _hostHwnd,
            isTopMost ? NativeMethods.HWND_TOPMOST : NativeMethods.HWND_NOTOPMOST,
            0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
    }

    public void Unload()
    {
        UninstallMouseWheelClampHook();
        _isPowerPointHost = false;
        _pptScrollbarHwnd = 0;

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

    private nint MouseWheelHookCallback(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0 && (int)wParam == NativeMethods.WM_MOUSEWHEEL && _hostHwnd != 0 && _isPowerPointHost)
        {
            var info = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
            nint targetHwnd = NativeMethods.WindowFromPoint(info.pt);

            if (targetHwnd != 0 && ContainsWindow(targetHwnd))
            {
                nint sbHwnd = FindPowerPointScrollbarHwnd();
                if (sbHwnd != 0)
                {
                    var si = new NativeMethods.SCROLLINFO
                    {
                        cbSize = (uint)Marshal.SizeOf<NativeMethods.SCROLLINFO>(),
                        fMask = NativeMethods.SIF_RANGE | NativeMethods.SIF_PAGE | NativeMethods.SIF_POS,
                    };

                    if (NativeMethods.GetScrollInfo(sbHwnd, NativeMethods.SB_CTL, ref si) && si.nMax > si.nMin)
                    {
                        int lastPos = si.nPage > 0
                            ? Math.Max(si.nMin, si.nMax - (int)si.nPage + 1)
                            : si.nMax;

                        short wheelDelta = unchecked((short)((info.mouseData >> 16) & 0xFFFF));

                        // Stop strictly at real Slide 1 when scrolling up, and real Last Slide when scrolling down.
                        if (wheelDelta > 0 && si.nPos <= si.nMin)
                        {
                            return 1;
                        }

                        if (wheelDelta < 0 && si.nPos >= lastPos)
                        {
                            return 1;
                        }
                    }
                }
            }
        }

        return NativeMethods.CallNextHookEx(_mouseHookHandle, nCode, wParam, lParam);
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
