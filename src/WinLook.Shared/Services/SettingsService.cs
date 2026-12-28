using Microsoft.Win32;
using WinLook.Ipc;

namespace WinLook.Services;

/// <summary>
/// Persists lightweight user preferences under HKCU\Software\WinLook.
/// </summary>
public sealed class SettingsService
{
    private const string SettingsKeyPath = @"Software\WinLook";
    private const string QuickPreviewEnabledValueName = "QuickPreviewEnabled";
    private const string AlwaysOnTopValueName = "AlwaysOnTop";
    private const string CloseOnFocusLostValueName = "CloseOnFocusLost";
    private const string AutoPlayMediaValueName = "AutoPlayMedia";
    private const string AutoResizeToContentValueName = "AutoResizeToContent";

    public bool GetQuickPreviewEnabled() => ReadBool(QuickPreviewEnabledValueName, defaultValue: true);
    public void SetQuickPreviewEnabled(bool enabled) => WriteBool(QuickPreviewEnabledValueName, enabled);

    public bool GetAlwaysOnTop() => ReadBool(AlwaysOnTopValueName, defaultValue: false);
    public void SetAlwaysOnTop(bool enabled) => WriteBool(AlwaysOnTopValueName, enabled);

    public bool GetCloseOnFocusLost() => ReadBool(CloseOnFocusLostValueName, defaultValue: false);
    public void SetCloseOnFocusLost(bool enabled) => WriteBool(CloseOnFocusLostValueName, enabled);

    public bool GetAutoPlayMedia() => ReadBool(AutoPlayMediaValueName, defaultValue: true);
    public void SetAutoPlayMedia(bool enabled) => WriteBool(AutoPlayMediaValueName, enabled);

    public bool GetAutoResizeToContent() => ReadBool(AutoResizeToContentValueName, defaultValue: true);
    public void SetAutoResizeToContent(bool enabled) => WriteBool(AutoResizeToContentValueName, enabled);

    public QuickLookSettings GetQuickLookSettings() => new(
        AlwaysOnTop: GetAlwaysOnTop(),
        CloseOnFocusLost: GetCloseOnFocusLost(),
        AutoPlayMedia: GetAutoPlayMedia(),
        AutoResizeToContent: GetAutoResizeToContent());

    private static bool ReadBool(string name, bool defaultValue)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(SettingsKeyPath, writable: false);
            if (key?.GetValue(name) is int val)
            {
                return val != 0;
            }
        }
        catch
        {
            // Fallback to default if registry read fails.
        }
        return defaultValue;
    }

    private static void WriteBool(string name, bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(SettingsKeyPath, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(SettingsKeyPath, writable: true);
            key?.SetValue(name, enabled ? 1 : 0, RegistryValueKind.DWord);
        }
        catch
        {
            // Ignore transient registry write errors.
        }
    }
}
