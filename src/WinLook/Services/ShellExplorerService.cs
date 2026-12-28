using System.Runtime.InteropServices;
using WinLook.Interop;

namespace WinLook.Services;

/// <summary>
/// Retrieves the selected file path from File Explorer (including Windows 11 tabs) or Desktop
/// via IShellWindows / IFolderView COM interfaces.
/// Caches COM references strictly while the preview window is open and releases them immediately on close.
/// </summary>
public sealed class ShellExplorerService : IDisposable
{
    private IShellWindows? _shellWindows;
    private object? _browserObj;
    private IShellBrowser? _shellBrowser;
    private IShellView? _shellView;
    private IFolderView? _folderView;
    private nint _activeTopHwnd;
    private nint _activeListHwnd;
    private bool _isDesktop;

    public nint ActiveExplorerHwnd => _activeTopHwnd;

    public bool TryAcquireSelection(nint foregroundHwnd, out string? selectedPath)
    {
        selectedPath = null;
        ReleaseSession();

        if (foregroundHwnd == 0) return false;

        string cls = NativeMethods.GetWindowClassName(foregroundHwnd);
        bool isDesktop = cls.Equals("Progman", StringComparison.Ordinal)
                      || cls.Equals("WorkerW", StringComparison.Ordinal);
        bool isExplorer = cls.Equals("CabinetWClass", StringComparison.Ordinal);

        if (!isDesktop && !isExplorer)
        {
            return false;
        }

        try
        {
            var shellWindowsType = Type.GetTypeFromCLSID(ShellGuids.CLSID_ShellWindows);
            if (shellWindowsType is null) return false;

            _shellWindows = (IShellWindows?)Activator.CreateInstance(shellWindowsType);
            if (_shellWindows is null) return false;

            bool bound = isDesktop
                ? TryBindDesktop(_shellWindows, foregroundHwnd)
                : TryBindExplorerTab(_shellWindows, foregroundHwnd);

            if (!bound || _folderView is null)
            {
                ReleaseSession();
                return false;
            }

            _activeTopHwnd = foregroundHwnd;
            _isDesktop = isDesktop;

            selectedPath = GetSelectedPathFromFolderView(_folderView);
            if (string.IsNullOrWhiteSpace(selectedPath))
            {
                ReleaseSession();
                return false;
            }

            return true;
        }
        catch
        {
            ReleaseSession();
            return false;
        }
    }

    /// <summary>
    /// Moves selection inside the active Explorer/Desktop window according to the arrow key
    /// without closing or reopening the preview window, and returns the newly selected path.
    /// </summary>
    public string? NavigateAndGetSelection(int vkCode)
    {
        if (_folderView is null) return null;

        string? previousPath = GetSelectedPathFromFolderView(_folderView);

        // 1. On Desktop (SysListView32) or when list HWND accepts key messages directly,
        //    send WM_KEYDOWN + WM_KEYUP for exact native 2D spatial navigation.
        if (_isDesktop && _activeListHwnd != 0 && NativeMethods.IsWindow(_activeListHwnd))
        {
            SendArrowKeyToWindow(_activeListHwnd, vkCode);
            string? afterMsg = GetSelectedPathFromFolderView(_folderView);
            if (!string.IsNullOrWhiteSpace(afterMsg) && !string.Equals(afterMsg, previousPath, StringComparison.OrdinalIgnoreCase))
            {
                return afterMsg;
            }
        }

        // 2. Direct IFolderView navigation (reliable even when PreviewWindow owns foreground focus).
        if (TryNavigateViaFolderView(_folderView, vkCode))
        {
            string? nextPath = GetSelectedPathFromFolderView(_folderView);
            if (!string.IsNullOrWhiteSpace(nextPath))
            {
                return nextPath;
            }
        }

        return previousPath;
    }

    private bool TryBindDesktop(IShellWindows shellWindows, nint desktopHwnd)
    {
        object empty1 = 0;
        object empty2 = 0;
        object? disp = shellWindows.FindWindowSW(
            ref empty1,
            ref empty2,
            ShellGuids.SWC_DESKTOP,
            out _,
            ShellGuids.SWFO_NEEDDISPATCH);

        if (disp is null) return false;

        if (!BindBrowserObject(disp))
        {
            SafeReleaseCom(disp);
            return false;
        }

        nint defView = NativeMethods.FindWindowExW(desktopHwnd, 0, "SHELLDLL_DefView", null);
        if (defView != 0)
        {
            _activeListHwnd = NativeMethods.FindWindowExW(defView, 0, "SysListView32", null);
        }

        return true;
    }

    private bool TryBindExplorerTab(IShellWindows shellWindows, nint explorerHwnd)
    {
        // In Windows 11 tabbed Explorer, multiple ShellTabWindowClass children exist.
        // Prefer the tab containing the focused SHELLDLL_DefView (exact active tab),
        // falling back to whichever ShellTabWindowClass / IShellView is actually visible.
        GetFocusedExplorerTargets(explorerHwnd, out nint focusedTabHwnd, out nint focusedDefViewHwnd);
        nint visibleTabHwnd = FindVisibleShellTab(explorerHwnd);

        int count = shellWindows.Count;
        object? visibleFallback = null;
        nint visibleFallbackView = 0;
        object? anyFallback = null;

        for (int i = 0; i < count; i++)
        {
            object? item = null;
            try
            {
                item = shellWindows.Item(i);
                if (item is not IWebBrowserApp webApp)
                {
                    SafeReleaseCom(item);
                    continue;
                }

                if ((nint)webApp.HWND != explorerHwnd)
                {
                    SafeReleaseCom(item);
                    continue;
                }

                int matchRank = GetTabMatchRank(item, focusedTabHwnd, focusedDefViewHwnd, visibleTabHwnd, out nint viewHwnd);
                if (matchRank == 3)
                {
                    // Exact match to the focused tab/view.
                    SafeReleaseCom(visibleFallback);
                    SafeReleaseCom(anyFallback);

                    if (BindBrowserObject(item))
                    {
                        _activeListHwnd = FindDirectUiChild(viewHwnd);
                        return true;
                    }

                    SafeReleaseCom(item);
                    return false;
                }

                if (matchRank >= 1)
                {
                    if (visibleFallback is null)
                    {
                        visibleFallback = item;
                        visibleFallbackView = viewHwnd;
                    }
                    else
                    {
                        SafeReleaseCom(item);
                    }
                    continue;
                }

                // Keep first matching HWND as fallback if ShellTabWindowClass isn't present (legacy Explorer).
                if (anyFallback is null)
                {
                    anyFallback = item;
                }
                else
                {
                    SafeReleaseCom(item);
                }
            }
            catch
            {
                SafeReleaseCom(item);
            }
        }

        if (visibleFallback is not null)
        {
            SafeReleaseCom(anyFallback);
            if (BindBrowserObject(visibleFallback))
            {
                _activeListHwnd = FindDirectUiChild(visibleFallbackView);
                return true;
            }
            SafeReleaseCom(visibleFallback);
        }

        if (anyFallback is not null)
        {
            if (BindBrowserObject(anyFallback))
            {
                return true;
            }
            SafeReleaseCom(anyFallback);
        }

        return false;
    }

    private static void GetFocusedExplorerTargets(nint explorerHwnd, out nint focusedTabHwnd, out nint focusedDefViewHwnd)
    {
        focusedTabHwnd = 0;
        focusedDefViewHwnd = 0;

        uint threadId = NativeMethods.GetWindowThreadProcessId(explorerHwnd, out _);
        if (threadId == 0) return;

        var gui = new NativeMethods.GUITHREADINFO { cbSize = Marshal.SizeOf<NativeMethods.GUITHREADINFO>() };
        if (!NativeMethods.GetGUIThreadInfo(threadId, ref gui) || gui.hwndFocus == 0)
        {
            return;
        }

        nint current = gui.hwndFocus;
        for (int depth = 0; depth < 16 && current != 0 && current != explorerHwnd; depth++)
        {
            string cls = NativeMethods.GetWindowClassName(current);
            if (focusedDefViewHwnd == 0 && cls.Equals("SHELLDLL_DefView", StringComparison.Ordinal))
            {
                focusedDefViewHwnd = current;
            }
            else if (focusedTabHwnd == 0 && cls.Equals("ShellTabWindowClass", StringComparison.Ordinal))
            {
                focusedTabHwnd = current;
                break;
            }

            current = NativeMethods.GetParent(current);
        }
    }

    private static nint FindVisibleShellTab(nint explorerHwnd)
    {
        nint child = 0;
        while ((child = NativeMethods.FindWindowExW(explorerHwnd, child, "ShellTabWindowClass", null)) != 0)
        {
            if (NativeMethods.IsWindowVisible(child))
            {
                return child;
            }
        }
        return 0;
    }

    /// <summary>
    /// Returns:
    /// 3 = exact match to the focused tab or focused SHELLDLL_DefView
    /// 2 = matches the visible ShellTabWindowClass child
    /// 1 = active IShellView window is visible
    /// 0 = not a match
    /// </summary>
    private static int GetTabMatchRank(
        object browserObj,
        nint focusedTabHwnd,
        nint focusedDefViewHwnd,
        nint visibleTabHwnd,
        out nint viewHwnd)
    {
        viewHwnd = 0;
        if (browserObj is not IServiceProviderCom sp) return 0;

        int hr = sp.QueryService(ShellGuids.SID_STopLevelBrowser, ShellGuids.IID_IShellBrowser, out object? sbObj);
        if (hr != 0 || sbObj is not IShellBrowser sb)
        {
            return 0;
        }

        IShellView? view = null;
        try
        {
            nint tabHwnd = 0;
            sb.GetWindow(out tabHwnd);

            if (sb.QueryActiveShellView(out view) == 0 && view is not null)
            {
                view.GetWindow(out viewHwnd);
            }

            if ((focusedTabHwnd != 0 && tabHwnd == focusedTabHwnd)
                || (focusedDefViewHwnd != 0 && viewHwnd == focusedDefViewHwnd))
            {
                return 3;
            }

            if (visibleTabHwnd != 0 && tabHwnd == visibleTabHwnd)
            {
                return 2;
            }

            if (viewHwnd != 0 && NativeMethods.IsWindowVisible(viewHwnd))
            {
                return 1;
            }

            return 0;
        }
        finally
        {
            // Do not FinalReleaseComObject here because QueryService may return a shared RCW
            // that BindBrowserObject will immediately acquire and own until ReleaseSession().
            _ = view;
        }
    }

    private bool BindBrowserObject(object browserObj)
    {
        if (browserObj is not IServiceProviderCom sp) return false;

        int hr = sp.QueryService(ShellGuids.SID_STopLevelBrowser, ShellGuids.IID_IShellBrowser, out object? sbObj);
        if (hr != 0 || sbObj is not IShellBrowser sb)
        {
            SafeReleaseCom(sbObj);
            return false;
        }

        if (sb.QueryActiveShellView(out IShellView? sv) != 0 || sv is null)
        {
            SafeReleaseCom(sbObj);
            return false;
        }

        if (sv is not IFolderView fv)
        {
            SafeReleaseCom(sv);
            SafeReleaseCom(sbObj);
            return false;
        }

        _browserObj = browserObj;
        _shellBrowser = sb;
        _shellView = sv;
        _folderView = fv;

        if (_activeListHwnd == 0 && sv.GetWindow(out nint viewHwnd) == 0 && viewHwnd != 0)
        {
            _activeListHwnd = FindDirectUiChild(viewHwnd);
        }

        return true;
    }

    private static nint FindDirectUiChild(nint shellDefViewHwnd)
    {
        if (shellDefViewHwnd == 0) return 0;
        nint dui = NativeMethods.FindWindowExW(shellDefViewHwnd, 0, "DirectUIHWND", null);
        if (dui != 0) return dui;
        nint lv = NativeMethods.FindWindowExW(shellDefViewHwnd, 0, "SysListView32", null);
        return lv != 0 ? lv : shellDefViewHwnd;
    }

    private static string? GetSelectedPathFromFolderView(IFolderView folderView)
    {
        object? arrayObj = null;
        IShellItem? item = null;
        nint pathPtr = 0;
        try
        {
            int hr = folderView.Items(ShellGuids.SVGIO_SELECTION, ShellGuids.IID_IShellItemArray, out arrayObj);
            if (hr != 0 || arrayObj is not IShellItemArray itemArray)
            {
                return null;
            }

            if (itemArray.GetCount(out uint count) != 0 || count == 0)
            {
                return null;
            }

            if (itemArray.GetItemAt(0, out item) != 0 || item is null)
            {
                return null;
            }

            if (item.GetDisplayName(ShellGuids.SIGDN_FILESYSPATH, out pathPtr) != 0 || pathPtr == 0)
            {
                return null;
            }

            return Marshal.PtrToStringUni(pathPtr);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (pathPtr != 0) Marshal.FreeCoTaskMem(pathPtr);
            SafeReleaseCom(item);
            SafeReleaseCom(arrayObj);
        }
    }

    private static void SendArrowKeyToWindow(nint hwnd, int vkCode)
    {
        uint scan = NativeMethods.MapVirtualKeyW((uint)vkCode, NativeMethods.MAPVK_VK_TO_VSC);
        nint lParamDown = (nint)(1u | (scan << 16) | (1u << 24)); // extended key bit
        nint lParamUp = (nint)(1u | (scan << 16) | (1u << 24) | (1u << 30) | (1u << 31));
        NativeMethods.SendMessageW(hwnd, NativeMethods.WM_KEYDOWN, vkCode, lParamDown);
        NativeMethods.SendMessageW(hwnd, NativeMethods.WM_KEYUP, vkCode, lParamUp);
    }

    private static bool TryNavigateViaFolderView(IFolderView folderView, int vkCode)
    {
        if (folderView.ItemCount(ShellGuids.SVGIO_ALLVIEW, out int count) != 0 || count <= 1)
        {
            return false;
        }

        if (folderView.GetFocusedItem(out int current) != 0 || current < 0 || current >= count)
        {
            if (folderView.GetSelectionMarkedItem(out current) != 0 || current < 0 || current >= count)
            {
                current = 0;
            }
        }

        int targetIndex = ComputeNextItemIndex(folderView, current, count, vkCode);
        if (targetIndex == current || targetIndex < 0 || targetIndex >= count)
        {
            return false;
        }

        const uint flags = ShellGuids.SVSI_SELECT
                         | ShellGuids.SVSI_DESELECTOTHERS
                         | ShellGuids.SVSI_ENSUREVISIBLE
                         | ShellGuids.SVSI_FOCUSED;

        return folderView.SelectItem(targetIndex, flags) == 0;
    }

    private static int ComputeNextItemIndex(IFolderView folderView, int current, int count, int vkCode)
    {
        // Attempt 2D spatial lookup for Up/Down/Left/Right when items have distinct 2D coordinates
        // (e.g. Large Icons / Tiles / Desktop). Cap spatial scan to avoid overhead on huge folders.
        if (count <= 1500 && TryGetItemPosition(folderView, current, out var curPt))
        {
            int spatialBest = FindSpatialNeighbor(folderView, current, count, curPt, vkCode);
            if (spatialBest >= 0)
            {
                return spatialBest;
            }
        }

        // Linear fallback (Details / List / Compact views).
        int delta = vkCode is NativeMethods.VK_RIGHT or NativeMethods.VK_DOWN ? 1 : -1;
        return Math.Clamp(current + delta, 0, count - 1);
    }

    private static int FindSpatialNeighbor(IFolderView folderView, int current, int count, NativeMethods.POINT curPt, int vkCode)
    {
        // Quick check whether the view is actually 2D or single-column Details view.
        bool hasHorizontalSpread = false;
        bool hasVerticalSpread = false;

        int bestIdx = -1;
        double bestScore = double.MaxValue;

        for (int i = 0; i < count; i++)
        {
            if (i == current) continue;
            if (!TryGetItemPosition(folderView, i, out var pt)) continue;

            int dx = pt.X - curPt.X;
            int dy = pt.Y - curPt.Y;

            if (Math.Abs(dx) > 10) hasHorizontalSpread = true;
            if (Math.Abs(dy) > 10) hasVerticalSpread = true;

            bool validDirection = vkCode switch
            {
                NativeMethods.VK_RIGHT => dx > 4,
                NativeMethods.VK_LEFT => dx < -4,
                NativeMethods.VK_DOWN => dy > 4,
                NativeMethods.VK_UP => dy < -4,
                _ => false,
            };

            if (!validDirection) continue;

            // Strongly prefer alignment along the perpendicular axis (same row for Left/Right, same column for Up/Down).
            double primary = vkCode is NativeMethods.VK_LEFT or NativeMethods.VK_RIGHT ? Math.Abs(dx) : Math.Abs(dy);
            double perp = vkCode is NativeMethods.VK_LEFT or NativeMethods.VK_RIGHT ? Math.Abs(dy) : Math.Abs(dx);
            double score = primary + perp * 4.0;

            if (score < bestScore)
            {
                bestScore = score;
                bestIdx = i;
            }
        }

        // In single-column Details view (no horizontal spread), Left/Right should fall back to linear +/-1.
        if (!hasHorizontalSpread && vkCode is NativeMethods.VK_LEFT or NativeMethods.VK_RIGHT)
        {
            return -1;
        }
        if (!hasVerticalSpread && vkCode is NativeMethods.VK_UP or NativeMethods.VK_DOWN)
        {
            return -1;
        }

        return bestIdx;
    }

    private static bool TryGetItemPosition(IFolderView folderView, int index, out NativeMethods.POINT pt)
    {
        pt = default;
        if (folderView.Item(index, out nint pidl) != 0 || pidl == 0)
        {
            return false;
        }

        try
        {
            return folderView.GetItemPosition(pidl, out pt) == 0;
        }
        finally
        {
            Marshal.FreeCoTaskMem(pidl);
        }
    }

    public void ReleaseSession()
    {
        // Note: _folderView and _shellView often share the same underlying RCW;
        // release carefully without double-releasing the same COM object.
        if (_folderView is not null && !ReferenceEquals(_folderView, _shellView))
        {
            SafeReleaseCom(_folderView);
        }
        _folderView = null;

        SafeReleaseCom(_shellView);
        _shellView = null;

        SafeReleaseCom(_shellBrowser);
        _shellBrowser = null;

        SafeReleaseCom(_browserObj);
        _browserObj = null;

        SafeReleaseCom(_shellWindows);
        _shellWindows = null;

        _activeTopHwnd = 0;
        _activeListHwnd = 0;
        _isDesktop = false;
    }

    private static void SafeReleaseCom(object? comObj)
    {
        if (comObj is not null && Marshal.IsComObject(comObj))
        {
            try
            {
                Marshal.FinalReleaseComObject(comObj);
            }
            catch
            {
                // Ignore if already released.
            }
        }
    }

    public void Dispose() => ReleaseSession();
}
