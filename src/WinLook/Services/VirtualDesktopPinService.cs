using System.Runtime.InteropServices;

namespace WinLook.Services;

/// <summary>
/// Pins or unpins a top-level HWND across all Windows 10/11 virtual desktops via the
/// ImmersiveShell COM service (IApplicationViewCollection + IVirtualDesktopPinnedApps).
/// Fails gracefully if an OS build changes undocumented vtable layouts.
/// </summary>
internal static class VirtualDesktopPinService
{
    private static readonly Guid CLSID_ImmersiveShell = new("C2F03A33-21F5-47FA-B4BB-156362A2F239");
    private static readonly Guid CLSID_VirtualDesktopPinnedApps = new("B5A399E7-1C87-46B8-88E9-FC5747B171BD");
    private static readonly Guid IID_IApplicationViewCollection = new("1841C6D7-4F9D-42C0-AF41-8747538F10E5");
    private static readonly Guid IID_IVirtualDesktopPinnedApps = new("4CE81583-1E4C-4632-A621-07A53543148F");

    public static bool SetPinnedOnAllDesktops(nint hwnd, bool pin)
    {
        if (hwnd == 0) return false;

        object? shellObj = null;
        object? viewCollectionObj = null;
        object? pinnedAppsObj = null;
        object? viewObj = null;

        try
        {
            var shellType = Type.GetTypeFromCLSID(CLSID_ImmersiveShell);
            if (shellType is null) return false;

            shellObj = Activator.CreateInstance(shellType);
            if (shellObj is not IServiceProviderShell sp) return false;

            int hr = sp.QueryService(IID_IApplicationViewCollection, IID_IApplicationViewCollection, out viewCollectionObj);
            if (hr != 0 || viewCollectionObj is not IApplicationViewCollection viewCollection)
            {
                return false;
            }

            hr = sp.QueryService(CLSID_VirtualDesktopPinnedApps, IID_IVirtualDesktopPinnedApps, out pinnedAppsObj);
            if (hr != 0 || pinnedAppsObj is not IVirtualDesktopPinnedApps pinnedApps)
            {
                return false;
            }

            hr = viewCollection.GetViewForHwnd(hwnd, out viewObj);
            if (hr != 0 || viewObj is null)
            {
                return false;
            }

            if (pin)
            {
                hr = pinnedApps.IsViewPinned(viewObj, out bool isPinned);
                if (hr == 0 && !isPinned)
                {
                    return pinnedApps.PinView(viewObj) == 0;
                }
                return hr == 0;
            }
            else
            {
                hr = pinnedApps.IsViewPinned(viewObj, out bool isPinned);
                if (hr == 0 && isPinned)
                {
                    return pinnedApps.UnpinView(viewObj) == 0;
                }
                return hr == 0;
            }
        }
        catch
        {
            // Gracefully ignore undocumented COM failures on unsupported Windows builds.
            return false;
        }
        finally
        {
            SafeReleaseCom(viewObj);
            SafeReleaseCom(pinnedAppsObj);
            SafeReleaseCom(viewCollectionObj);
            SafeReleaseCom(shellObj);
        }
    }

    private static void SafeReleaseCom(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
        {
            try
            {
                Marshal.FinalReleaseComObject(obj);
            }
            catch
            {
                // Ignore if already released.
            }
        }
    }

    [ComImport]
    [Guid("6D5140C1-7436-11CE-8034-00AA006009FA")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IServiceProviderShell
    {
        [PreserveSig]
        int QueryService(in Guid guidService, in Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object? ppvObject);
    }

    [ComImport]
    [Guid("1841C6D7-4F9D-42C0-AF41-8747538F10E5")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationViewCollection
    {
        [PreserveSig] int GetViews(out object? array);
        [PreserveSig] int GetViewsByZOrder(out object? array);
        [PreserveSig] int GetViewsByAppUserModelId([MarshalAs(UnmanagedType.LPWStr)] string id, out object? array);
        [PreserveSig] int GetViewForHwnd(nint hwnd, [MarshalAs(UnmanagedType.IUnknown)] out object? view);
    }

    [ComImport]
    [Guid("4CE81583-1E4C-4632-A621-07A53543148F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IVirtualDesktopPinnedApps
    {
        [PreserveSig] int IsAppIdPinned([MarshalAs(UnmanagedType.LPWStr)] string appId, [MarshalAs(UnmanagedType.Bool)] out bool pinned);
        [PreserveSig] int PinAppID([MarshalAs(UnmanagedType.LPWStr)] string appId);
        [PreserveSig] int UnpinAppID([MarshalAs(UnmanagedType.LPWStr)] string appId);
        [PreserveSig] int IsViewPinned([MarshalAs(UnmanagedType.IUnknown)] object applicationView, [MarshalAs(UnmanagedType.Bool)] out bool pinned);
        [PreserveSig] int PinView([MarshalAs(UnmanagedType.IUnknown)] object applicationView);
        [PreserveSig] int UnpinView([MarshalAs(UnmanagedType.IUnknown)] object applicationView);
    }
}
