using Microsoft.Win32;
using Windows.ApplicationModel;

namespace WinLook.Services;

/// <summary>
/// Manages Run on Startup via HKCU\Software\Microsoft\Windows\CurrentVersion\Run,
/// or via packaged StartupTask when running with MSIX package identity.
/// </summary>
public sealed class StartupService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppValueName = "WinLook";
    private const string PackagedTaskId = "WinLookStartup";

    private static bool HasPackageIdentity()
    {
        try
        {
            _ = Package.Current.Id;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool IsEnabled()
    {
        if (HasPackageIdentity())
        {
            try
            {
                var task = StartupTask.GetAsync(PackagedTaskId).AsTask().GetAwaiter().GetResult();
                return task.State is StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy;
            }
            catch
            {
                return false;
            }
        }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            var raw = key?.GetValue(AppValueName) as string;
            if (string.IsNullOrWhiteSpace(raw)) return false;

            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath)) return true;

            var unquoted = raw.Trim().Trim('"');
            return string.Equals(unquoted, exePath, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public bool SetEnabled(bool enabled)
    {
        if (HasPackageIdentity())
        {
            try
            {
                var task = StartupTask.GetAsync(PackagedTaskId).AsTask().GetAwaiter().GetResult();
                if (enabled)
                {
                    var result = task.RequestEnableAsync().AsTask().GetAwaiter().GetResult();
                    return result is StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy;
                }

                task.Disable();
                return false;
            }
            catch
            {
                return IsEnabled();
            }
        }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);

            if (key is null) return false;

            if (enabled)
            {
                var exePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath)) return false;
                key.SetValue(AppValueName, $"\"{exePath}\"", RegistryValueKind.String);
                return true;
            }
            else
            {
                key.DeleteValue(AppValueName, throwOnMissingValue: false);
                return false;
            }
        }
        catch
        {
            return IsEnabled();
        }
    }
}
