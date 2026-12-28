using Microsoft.Win32;

namespace WinLook.Host.Services;

/// <summary>
/// Manages Run on Startup via HKCU\Software\Microsoft\Windows\CurrentVersion\Run.
/// Pure registry implementation with zero WinRT dependency.
/// </summary>
public sealed class StartupService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppValueName = "WinLook";

    public bool IsEnabled()
    {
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
