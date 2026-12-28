using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace WinLook.Interop;

internal static class ShellGuids
{
    public static readonly Guid CLSID_ShellWindows = new("9BA05972-F6A8-11CF-A442-00A0C90A8F39");
    public static readonly Guid SID_STopLevelBrowser = new("4C96BE40-915C-11CF-99D3-00AA004AE837");
    public static readonly Guid IID_IShellBrowser = new("000214E2-0000-0000-C000-000000000046");
    public static readonly Guid IID_IShellItem = new("43826D1E-E718-42EE-BC55-A1E261C37BFE");
    public static readonly Guid IID_IShellItemArray = new("B63EA76D-1F85-456F-A19C-48159EFA858B");
    public static readonly Guid IID_IPreviewHandler = new("8895B1C6-B41F-4C1C-A562-0D564250836F");
    public static readonly Guid IID_IUnknown = new("00000000-0000-0000-C000-000000000046");
    public static readonly Guid IID_IDataTransferManagerInterop = new("3A3DCD6C-3EAB-43DC-BCDE-45671CE800C8");

    public const int SWC_DESKTOP = 0x08;
    public const int SWFO_NEEDDISPATCH = 0x01;

    public const uint SVGIO_SELECTION = 0x00000001;
    public const uint SVGIO_ALLVIEW = 0x00000002;

    public const uint SVSI_SELECT = 0x00000001;
    public const uint SVSI_DESELECTOTHERS = 0x00000004;
    public const uint SVSI_ENSUREVISIBLE = 0x00000008;
    public const uint SVSI_FOCUSED = 0x00000010;

    public const uint SIGDN_FILESYSPATH = 0x80058000;
}

[ComImport]
[Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85")]
[InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface IShellWindows
{
    int Count { get; }

    [return: MarshalAs(UnmanagedType.IDispatch)]
    object? Item([MarshalAs(UnmanagedType.Struct)] object index);

    [return: MarshalAs(UnmanagedType.IUnknown)]
    object _NewEnum();

    void Register([MarshalAs(UnmanagedType.IDispatch)] object pid, int hwnd, int swClass, out int plCookie);
    void RegisterPending(int lThreadId, ref object pvarloc, ref object pvarlocRoot, int swClass, out int plCookie);
    void Revoke(int lCookie);
    void OnNavigate(int lCookie, ref object pvarLoc);
    void OnActivated(int lCookie, bool fActive);

    [return: MarshalAs(UnmanagedType.IDispatch)]
    object? FindWindowSW(
        [MarshalAs(UnmanagedType.Struct)] ref object pvarLoc,
        [MarshalAs(UnmanagedType.Struct)] ref object pvarLocRoot,
        int swClass,
        out int pHWND,
        int swfwOptions);
}

[ComImport]
[Guid("0002DF05-0000-0000-C000-000000000046")]
[InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface IWebBrowserApp
{
    // IDispatch / IWebBrowser slots up to HWND
    void GoBack();
    void GoForward();
    void GoHome();
    void GoSearch();
    void Navigate(string URL, ref object Flags, ref object TargetFrameName, ref object PostData, ref object Headers);
    void Refresh();
    void Refresh2(ref object Level);
    void Stop();
    object Application { [return: MarshalAs(UnmanagedType.IDispatch)] get; }
    object Parent { [return: MarshalAs(UnmanagedType.IDispatch)] get; }
    object Container { [return: MarshalAs(UnmanagedType.IDispatch)] get; }
    object Document { [return: MarshalAs(UnmanagedType.IDispatch)] get; }
    bool TopLevelContainer { get; }
    string Type { get; }
    int Left { get; set; }
    int Top { get; set; }
    int Width { get; set; }
    int Height { get; set; }
    string LocationName { get; }
    string LocationURL { get; }
    bool Busy { get; }
    void Quit();
    void ClientToWindow(ref int pcx, ref int pcy);
    void PutProperty(string Property, object vtValue);
    object GetProperty(string Property);
    string Name { get; }
    long HWND { get; }
}

[ComImport]
[Guid("6D5140C1-7436-11CE-8034-00AA006009FA")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IServiceProviderCom
{
    [PreserveSig]
    int QueryService(in Guid guidService, in Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object? ppvObject);
}

[ComImport]
[Guid("000214E2-0000-0000-C000-000000000046")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IShellBrowser
{
    [PreserveSig] int GetWindow(out nint phwnd);
    [PreserveSig] int ContextSensitiveHelp([MarshalAs(UnmanagedType.Bool)] bool fEnterMode);
    [PreserveSig] int InsertMenusSB(nint hmenuShared, nint lpMenuWidths);
    [PreserveSig] int SetMenuSB(nint hmenuShared, nint holemenuRes, nint hwndActiveObject);
    [PreserveSig] int RemoveMenusSB(nint hmenuShared);
    [PreserveSig] int SetStatusTextSB([MarshalAs(UnmanagedType.LPWStr)] string? pszStatusText);
    [PreserveSig] int EnableModelessSB([MarshalAs(UnmanagedType.Bool)] bool fEnable);
    [PreserveSig] int TranslateAcceleratorSB(nint pmsg, ushort wID);
    [PreserveSig] int BrowseObject(nint pidl, uint wFlags);
    [PreserveSig] int GetViewStateStream(uint grfMode, out nint ppStrm);
    [PreserveSig] int GetControlWindow(uint id, out nint lphwnd);
    [PreserveSig] int SendControlMsg(uint id, uint uMsg, nint wParam, nint lParam, out nint pret);
    [PreserveSig] int QueryActiveShellView(out IShellView? ppshv);
}

[ComImport]
[Guid("000214E3-0000-0000-C000-000000000046")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IShellView
{
    [PreserveSig] int GetWindow(out nint phwnd);
    [PreserveSig] int ContextSensitiveHelp([MarshalAs(UnmanagedType.Bool)] bool fEnterMode);
}

[ComImport]
[Guid("CDE725B0-CCC9-4519-917E-325D72FAB4CE")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IFolderView
{
    [PreserveSig] int GetCurrentViewMode(out uint pViewMode);
    [PreserveSig] int SetCurrentViewMode(uint viewMode);
    [PreserveSig] int GetFolder(in Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object? ppv);
    [PreserveSig] int Item(int iItemIndex, out nint ppidl);
    [PreserveSig] int ItemCount(uint uFlags, out int pcItems);
    [PreserveSig] int Items(uint uFlags, in Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object? ppv);
    [PreserveSig] int GetSelectionMarkedItem(out int piItem);
    [PreserveSig] int GetFocusedItem(out int piItem);
    [PreserveSig] int GetItemPosition(nint pidl, out NativeMethods.POINT ppt);
    [PreserveSig] int GetSpacing(ref NativeMethods.POINT ppt);
    [PreserveSig] int GetDefaultSpacing(out NativeMethods.POINT ppt);
    [PreserveSig] int GetAutoArrange();
    [PreserveSig] int SelectItem(int iItem, uint dwFlags);
    [PreserveSig] int SelectAndPositionItems(uint cidl, nint apidl, nint apt, uint dwFlags);
}

[ComImport]
[Guid("B63EA76D-1F85-456F-A19C-48159EFA858B")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IShellItemArray
{
    [PreserveSig] int BindToHandler(nint pbc, in Guid bhid, in Guid riid, out nint ppvOut);
    [PreserveSig] int GetPropertyStore(int flags, in Guid riid, out nint ppv);
    [PreserveSig] int GetPropertyDescriptionList(nint keyType, in Guid riid, out nint ppv);
    [PreserveSig] int GetAttributes(int attribFlags, uint sfgaoMask, out uint psfgaoAttribs);
    [PreserveSig] int GetCount(out uint pdwNumItems);
    [PreserveSig] int GetItemAt(uint dwIndex, out IShellItem? ppsi);
    [PreserveSig] int EnumItems(out nint ppenumShellItems);
}

[ComImport]
[Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IShellItem
{
    [PreserveSig] int BindToHandler(nint pbc, in Guid bhid, in Guid riid, out nint ppv);
    [PreserveSig] int GetParent(out IShellItem? ppsi);
    [PreserveSig] int GetDisplayName(uint sigdnName, out nint ppszName);
    [PreserveSig] int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
    [PreserveSig] int Compare(IShellItem psi, uint hint, out int piOrder);
}

// ---- Windows Shell IPreviewHandler fallback ----
[ComImport]
[Guid("8895B1C6-B41F-4C1C-A562-0D564250836F")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPreviewHandler
{
    [PreserveSig] int SetWindow(nint hwnd, in NativeMethods.RECT prc);
    [PreserveSig] int SetRect(in NativeMethods.RECT prc);
    [PreserveSig] int DoPreview();
    [PreserveSig] int Unload();
    [PreserveSig] int SetFocus();
    [PreserveSig] int QueryFocus(out nint phwnd);
    [PreserveSig] int TranslateAccelerator(in NativeMethods.MSG pmsg);
}

[ComImport]
[Guid("196BF9A5-B346-4EF0-AA1E-5DDBD7676881")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPreviewHandlerVisuals
{
    [PreserveSig] int SetBackgroundColor(uint color);
    [PreserveSig] int SetFont(nint plf);
    [PreserveSig] int SetTextColor(uint color);
}

[ComImport]
[Guid("B7D14566-0509-4CCE-A71F-0A554233BD9B")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IInitializeWithFile
{
    [PreserveSig] int Initialize([MarshalAs(UnmanagedType.LPWStr)] string pszFilePath, uint grfMode);
}

[ComImport]
[Guid("B824B49D-22AC-4161-AC8A-9916E8FA3F7F")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IInitializeWithStream
{
    [PreserveSig] int Initialize(IStream pstream, uint grfMode);
}

[ComImport]
[Guid("7F73BE3F-FB79-493C-A6C7-7EE14E245841")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IInitializeWithItem
{
    [PreserveSig] int Initialize(IShellItem psi, uint grfMode);
}

// ---- Native Windows 11 Share UI ----
[ComImport]
[Guid("3A3DCD6C-3EAB-43DC-BCDE-45671CE800C8")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IDataTransferManagerInterop
{
    [PreserveSig]
    int GetForWindow(nint appWindow, in Guid riid, out nint dataTransferManager);

    [PreserveSig]
    int ShowShareUIForWindow(nint appWindow);
}
