using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using WinLook.Logging;
using WinLook.Models;

namespace WinLook.Services;

/// <summary>
/// Displays native Windows 11 toast notifications for available updates using Windows App SDK's
/// AppNotificationManager. Silent by default so WinLook stays non-intrusive.
/// </summary>
public sealed class UpdateNotificationService : IDisposable
{
    private const string NotificationTag = "winlook-update";
    private const string NotificationGroup = "winlook-updates";

    private bool _registered;
    private bool _disposed;

    public event EventHandler<string>? ActionInvoked;

    public void Initialize()
    {
        if (_registered || _disposed) return;

        try
        {
            var manager = AppNotificationManager.Default;
            manager.NotificationInvoked += OnNotificationInvoked;

            string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "WinLook.ico");
            if (File.Exists(iconPath))
            {
                manager.Register("WinLook", new Uri(iconPath));
            }
            else
            {
                manager.Register();
            }

            _registered = true;
        }
        catch (Exception ex)
        {
            CrashLogger.Log("UpdateNotificationService.Initialize", ex);
        }
    }

    public void ShowUpdateAvailable(UpdateReleaseInfo release, UpdateNotificationMode mode)
    {
        if (_disposed || mode == UpdateNotificationMode.Off) return;

        if (!_registered)
        {
            Initialize();
            if (!_registered) return;
        }

        try
        {
            string summary = ExtractConciseSummary(release.ReleaseNotesMarkdown);
            var builder = new AppNotificationBuilder()
                .AddArgument("action", "open")
                .AddArgument("version", release.LatestVersion)
                .AddText($"WinLook v{release.LatestVersion} is available")
                .AddText(summary)
                .AddButton(new AppNotificationButton("Update Now")
                    .AddArgument("action", "download")
                    .AddArgument("version", release.LatestVersion))
                .AddButton(new AppNotificationButton("Release Notes")
                    .AddArgument("action", "open")
                    .AddArgument("version", release.LatestVersion));

            if (mode == UpdateNotificationMode.Silent)
            {
                builder.MuteAudio();
            }

            var notification = builder.BuildNotification();
            notification.Tag = NotificationTag;
            notification.Group = NotificationGroup;
            notification.Expiration = DateTimeOffset.Now.AddDays(3);

            AppNotificationManager.Default.Show(notification);
        }
        catch (Exception ex)
        {
            CrashLogger.Log("UpdateNotificationService.Show", ex);
        }
    }

    private void OnNotificationInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
    {
        string action = "open";
        if (args.Arguments is not null && args.Arguments.TryGetValue("action", out string? val) && !string.IsNullOrWhiteSpace(val))
        {
            action = val;
        }

        ActionInvoked?.Invoke(this, action);
    }

    private static string ExtractConciseSummary(string markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return "Click to view release notes or update automatically.";
        }

        foreach (string rawLine in markdown.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("```")) continue;

            if (line.StartsWith("- ") || line.StartsWith("* "))
            {
                line = line[2..].Trim();
            }

            line = line.Replace("**", string.Empty).Replace("__", string.Empty).Replace("`", string.Empty).Trim();
            if (line.Length >= 8)
            {
                return line.Length > 140 ? line[..137] + "..." : line;
            }
        }

        return "Click to view release notes or update automatically.";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_registered)
        {
            try
            {
                var manager = AppNotificationManager.Default;
                manager.NotificationInvoked -= OnNotificationInvoked;
                manager.Unregister();
            }
            catch
            {
                // Ignore unregister errors on shutdown.
            }
            _registered = false;
        }
    }
}
