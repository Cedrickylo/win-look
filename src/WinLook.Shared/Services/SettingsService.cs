using System.Globalization;
using Microsoft.Win32;
using WinLook.Ipc;
using WinLook.Models;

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

    private const string AutoUpdateEnabledValueName = "AutoUpdateEnabled";
    private const string UpdateCheckIntervalDaysValueName = "UpdateCheckIntervalDays";
    private const string UpdateNotificationModeValueName = "UpdateNotificationMode";
    private const string LastUpdateCheckUtcValueName = "LastUpdateCheckUtc";
    private const string SkippedUpdateVersionValueName = "SkippedUpdateVersion";
    private const string LastReleaseETagValueName = "LastReleaseETag";

    public const int DefaultUpdateCheckIntervalDays = 7;
    public const int MinUpdateCheckIntervalDays = 1;
    public const int MaxUpdateCheckIntervalDays = 365;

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

    public bool GetAutoUpdateEnabled() => ReadBool(AutoUpdateEnabledValueName, defaultValue: true);
    public void SetAutoUpdateEnabled(bool enabled) => WriteBool(AutoUpdateEnabledValueName, enabled);

    public int GetUpdateCheckIntervalDays() =>
        Math.Clamp(ReadInt(UpdateCheckIntervalDaysValueName, DefaultUpdateCheckIntervalDays), MinUpdateCheckIntervalDays, MaxUpdateCheckIntervalDays);

    public void SetUpdateCheckIntervalDays(int days) =>
        WriteInt(UpdateCheckIntervalDaysValueName, Math.Clamp(days, MinUpdateCheckIntervalDays, MaxUpdateCheckIntervalDays));

    public UpdateNotificationMode GetUpdateNotificationMode()
    {
        int raw = ReadInt(UpdateNotificationModeValueName, (int)UpdateNotificationMode.Silent);
        return Enum.IsDefined(typeof(UpdateNotificationMode), raw)
            ? (UpdateNotificationMode)raw
            : UpdateNotificationMode.Silent;
    }

    public void SetUpdateNotificationMode(UpdateNotificationMode mode) =>
        WriteInt(UpdateNotificationModeValueName, (int)mode);

    public DateTimeOffset? GetLastUpdateCheckUtc()
    {
        string? raw = ReadString(LastUpdateCheckUtcValueName);
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)
            ? dto.ToUniversalTime()
            : null;
    }

    public void SetLastUpdateCheckUtc(DateTimeOffset? utcTime) =>
        WriteString(LastUpdateCheckUtcValueName, utcTime?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));

    public string? GetSkippedUpdateVersion() => ReadString(SkippedUpdateVersionValueName);
    public void SetSkippedUpdateVersion(string? version) => WriteString(SkippedUpdateVersionValueName, string.IsNullOrWhiteSpace(version) ? null : version.Trim());

    public string? GetLastReleaseETag() => ReadString(LastReleaseETagValueName);
    public void SetLastReleaseETag(string? etag) => WriteString(LastReleaseETagValueName, string.IsNullOrWhiteSpace(etag) ? null : etag.Trim());

    public UpdateSettings GetUpdateSettings() => new(
        AutoCheckEnabled: GetAutoUpdateEnabled(),
        CheckIntervalDays: GetUpdateCheckIntervalDays(),
        NotificationMode: GetUpdateNotificationMode(),
        LastCheckedUtc: GetLastUpdateCheckUtc()?.ToString("O", CultureInfo.InvariantCulture),
        SkippedVersion: GetSkippedUpdateVersion());

    public void ApplyUpdateSettings(UpdateSettings settings)
    {
        SetAutoUpdateEnabled(settings.AutoCheckEnabled);
        SetUpdateCheckIntervalDays(settings.CheckIntervalDays);
        SetUpdateNotificationMode(settings.NotificationMode);
    }

    private static bool ReadBool(string name, bool defaultValue) =>
        ReadInt(name, defaultValue ? 1 : 0) != 0;

    private static void WriteBool(string name, bool enabled) =>
        WriteInt(name, enabled ? 1 : 0);

    private static int ReadInt(string name, int defaultValue)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(SettingsKeyPath, writable: false);
            if (key?.GetValue(name) is int val)
            {
                return val;
            }
        }
        catch
        {
            // Fallback to default if registry read fails.
        }
        return defaultValue;
    }

    private static void WriteInt(string name, int value)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(SettingsKeyPath, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(SettingsKeyPath, writable: true);
            key?.SetValue(name, value, RegistryValueKind.DWord);
        }
        catch
        {
            // Ignore transient registry write errors.
        }
    }

    private static string? ReadString(string name)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(SettingsKeyPath, writable: false);
            return key?.GetValue(name) as string;
        }
        catch
        {
            return null;
        }
    }

    private static void WriteString(string name, string? value)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(SettingsKeyPath, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(SettingsKeyPath, writable: true);
            if (key is null) return;

            if (value is null)
            {
                key.DeleteValue(name, throwOnMissingValue: false);
            }
            else
            {
                key.SetValue(name, value, RegistryValueKind.String);
            }
        }
        catch
        {
            // Ignore transient registry write errors.
        }
    }
}
