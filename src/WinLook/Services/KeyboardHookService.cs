using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using WinLook.Interop;

namespace WinLook.Services;

/// <summary>
/// Global WH_KEYBOARD_LL hook that triggers Spacebar Quick Preview strictly on
/// File Explorer (CabinetWClass) or Desktop (Progman / WorkerW) file lists,
/// ignoring inline file rename and text input controls, and intercepts Space/Esc/Arrows while open.
/// </summary>
public sealed class KeyboardHookService : IDisposable
{
    private readonly DispatcherQueue _dispatcherQueue;
    private readonly NativeMethods.LowLevelKeyboardProc _hookProc;
    private nint _hookHandle;
    private bool _enabled = true;
    private bool _disposed;

    public Func<bool>? IsPreviewOpenProvider { get; set; }
    public Func<nint>? PreviewWindowHwndProvider { get; set; }
    public Func<nint>? ShellPreviewHostHwndProvider { get; set; }
    public Func<nint>? ActiveExplorerHwndProvider { get; set; }

    public event EventHandler<nint>? SpaceTriggerRequested;
    public event EventHandler? CloseRequested;
    public event EventHandler<int>? ArrowNavigationRequested;

    public bool IsEnabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value) return;
            _enabled = value;
            if (_enabled)
            {
                InstallHook();
            }
            else
            {
                UninstallHook();
            }
        }
    }

    public KeyboardHookService(DispatcherQueue dispatcherQueue)
    {
        _dispatcherQueue = dispatcherQueue;
        _hookProc = HookCallback;
        InstallHook();
    }

    private void InstallHook()
    {
        if (_disposed || _hookHandle != 0) return;
        nint hMod = NativeMethods.GetModuleHandleW(null);
        _hookHandle = NativeMethods.SetWindowsHookExW(NativeMethods.WH_KEYBOARD_LL, _hookProc, hMod, 0);
    }

    private void UninstallHook()
    {
        if (_hookHandle == 0) return;
        NativeMethods.UnhookWindowsHookEx(_hookHandle);
        _hookHandle = 0;
    }

    private unsafe nint HookCallback(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0 && _enabled && (int)wParam == NativeMethods.WM_KEYDOWN)
        {
            // Direct pointer read (zero marshaling allocation on every keystroke system-wide).
            var info = (NativeMethods.KBDLLHOOKSTRUCT*)lParam;

            // Fast-path exit: when preview is closed, ignore 99.9% of keys in 2 CPU instructions
            // before touching GetAsyncKeyState or GetForegroundWindow.
            int vk = (int)info->vkCode;
            bool isOpen = IsPreviewOpenProvider?.Invoke() ?? false;

            if (!isOpen)
            {
                if (vk == NativeMethods.VK_SPACE
                    && (info->flags & (NativeMethods.LLKHF_INJECTED | NativeMethods.LLKHF_LOWER_IL_INJECTED)) == 0
                    && !AreModifiersHeld())
                {
                    nint fgHwnd = NativeMethods.GetForegroundWindow();
                    if (IsEligibleExplorerOrDesktopFocus(fgHwnd))
                    {
                        nint capturedFg = fgHwnd;
                        _dispatcherQueue.TryEnqueue(() => SpaceTriggerRequested?.Invoke(this, capturedFg));
                        return 1;
                    }
                }
            }
            else if ((vk is NativeMethods.VK_SPACE or NativeMethods.VK_ESCAPE
                      or NativeMethods.VK_LEFT or NativeMethods.VK_RIGHT or NativeMethods.VK_UP or NativeMethods.VK_DOWN)
                     && (info->flags & (NativeMethods.LLKHF_INJECTED | NativeMethods.LLKHF_LOWER_IL_INJECTED)) == 0
                     && ShouldInterceptWhileOpen()
                     && !AreModifiersHeld())
            {
                if (vk is NativeMethods.VK_SPACE or NativeMethods.VK_ESCAPE)
                {
                    _dispatcherQueue.TryEnqueue(() => CloseRequested?.Invoke(this, EventArgs.Empty));
                    return 1;
                }

                int capturedVk = vk;
                _dispatcherQueue.TryEnqueue(() => ArrowNavigationRequested?.Invoke(this, capturedVk));
                return 1;
            }
        }

        return NativeMethods.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
    }

    private bool ShouldInterceptWhileOpen()
    {
        nint fg = NativeMethods.GetForegroundWindow();
        if (fg == 0) return false;

        nint previewHwnd = PreviewWindowHwndProvider?.Invoke() ?? 0;
        if (previewHwnd != 0 && (fg == previewHwnd || NativeMethods.IsChild(previewHwnd, fg)))
        {
            return true;
        }

        nint hostHwnd = ShellPreviewHostHwndProvider?.Invoke() ?? 0;
        if (hostHwnd != 0 && (fg == hostHwnd || NativeMethods.IsChild(hostHwnd, fg)))
        {
            return true;
        }

        nint explorerHwnd = ActiveExplorerHwndProvider?.Invoke() ?? 0;
        if (explorerHwnd != 0 && (fg == explorerHwnd || NativeMethods.IsChild(explorerHwnd, fg)))
        {
            // Still avoid hijacking if the user clicked into Explorer's rename box or search bar.
            return IsEligibleExplorerOrDesktopFocus(fg);
        }

        return false;
    }

    private static bool AreModifiersHeld()
    {
        return (NativeMethods.GetAsyncKeyState(NativeMethods.VK_CONTROL) & 0x8000) != 0
            || (NativeMethods.GetAsyncKeyState(NativeMethods.VK_MENU) & 0x8000) != 0
            || (NativeMethods.GetAsyncKeyState(NativeMethods.VK_SHIFT) & 0x8000) != 0
            || (NativeMethods.GetAsyncKeyState(NativeMethods.VK_LWIN) & 0x8000) != 0
            || (NativeMethods.GetAsyncKeyState(NativeMethods.VK_RWIN) & 0x8000) != 0;
    }

    private static bool IsEligibleExplorerOrDesktopFocus(nint fgHwnd)
    {
        if (fgHwnd == 0) return false;

        string rootClass = NativeMethods.GetWindowClassName(fgHwnd);
        bool isExplorer = rootClass.Equals("CabinetWClass", StringComparison.Ordinal);
        bool isDesktop = rootClass.Equals("Progman", StringComparison.Ordinal)
                      || rootClass.Equals("WorkerW", StringComparison.Ordinal);

        if (!isExplorer && !isDesktop)
        {
            return false;
        }

        uint threadId = NativeMethods.GetWindowThreadProcessId(fgHwnd, out _);
        if (threadId == 0) return false;

        var gui = new NativeMethods.GUITHREADINFO { cbSize = Marshal.SizeOf<NativeMethods.GUITHREADINFO>() };
        if (!NativeMethods.GetGUIThreadInfo(threadId, ref gui))
        {
            return false;
        }

        nint focusHwnd = gui.hwndFocus;
        if (focusHwnd == 0)
        {
            // Desktop occasionally reports focusHwnd == 0 when Progman/WorkerW itself holds focus;
            // verify a SHELLDLL_DefView exists in that desktop window.
            return isDesktop && NativeMethods.FindWindowExW(fgHwnd, 0, "SHELLDLL_DefView", null) != 0;
        }

        string focusClass = NativeMethods.GetWindowClassName(focusHwnd);

        // Explicitly reject text editing / inline renaming / address bar / search bar / nav tree controls.
        if (IsTextInputOrNonFileListClass(focusClass))
        {
            return false;
        }

        // Focus must be the shell file list itself (DirectUIHWND / SysListView32 / SHELLDLL_DefView)
        // or a non-edit child hosted inside SHELLDLL_DefView.
        if (focusClass.Equals("SHELLDLL_DefView", StringComparison.Ordinal))
        {
            return true;
        }

        if (focusClass.Equals("DirectUIHWND", StringComparison.Ordinal)
            || focusClass.Equals("SysListView32", StringComparison.Ordinal))
        {
            return HasAncestorClass(focusHwnd, fgHwnd, "SHELLDLL_DefView");
        }

        return false;
    }

    private static bool IsTextInputOrNonFileListClass(string className)
    {
        if (string.IsNullOrEmpty(className)) return true;

        return className.Equals("Edit", StringComparison.OrdinalIgnoreCase)
            || className.Contains("Edit", StringComparison.OrdinalIgnoreCase)
            || className.Contains("TextBox", StringComparison.OrdinalIgnoreCase)
            || className.Contains("RichEdit", StringComparison.OrdinalIgnoreCase)
            || className.Contains("Search", StringComparison.OrdinalIgnoreCase)
            || className.Contains("ComboBox", StringComparison.OrdinalIgnoreCase)
            || className.Contains("InputSite", StringComparison.OrdinalIgnoreCase)
            || className.Contains("DesktopChildSiteBridge", StringComparison.OrdinalIgnoreCase)
            || className.Equals("SysTreeView32", StringComparison.OrdinalIgnoreCase)
            || className.Equals("ToolbarWindow32", StringComparison.OrdinalIgnoreCase)
            || className.Equals("Button", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasAncestorClass(nint hwnd, nint stopAtHwnd, string targetClass)
    {
        nint current = hwnd;
        for (int depth = 0; depth < 12 && current != 0; depth++)
        {
            current = NativeMethods.GetParent(current);
            if (current == 0) break;

            if (NativeMethods.GetWindowClassName(current).Equals(targetClass, StringComparison.Ordinal))
            {
                return true;
            }

            if (current == stopAtHwnd) break;
        }
        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        UninstallHook();
    }
}
