namespace WinLook.Models;

public enum UpdateNotificationMode
{
    Off = 0,
    Silent = 1,
    WithSound = 2,
}

public enum UpdateCheckState
{
    Idle = 0,
    Checking = 1,
    UpToDate = 2,
    UpdateAvailable = 3,
    Offline = 4,
    Error = 5,
    Downloading = 6,
    Verifying = 7,
    Installing = 8,
}

public sealed record UpdateSettings(
    bool AutoCheckEnabled,
    int CheckIntervalDays,
    UpdateNotificationMode NotificationMode,
    string? LastCheckedUtc,
    string? SkippedVersion);

public sealed record UpdateReleaseInfo(
    string CurrentVersion,
    string LatestVersion,
    string TagName,
    string Title,
    string ReleaseNotesMarkdown,
    string HtmlUrl,
    DateTimeOffset PublishedAtUtc,
    string AssetName,
    string AssetDownloadUrl,
    long AssetSizeBytes,
    string? ChecksumsDownloadUrl,
    bool IsPortableMode,
    bool IsUpdateAvailable);

public sealed record UpdateProgressInfo(
    UpdateCheckState State,
    double ProgressPercent,
    long BytesDownloaded,
    long TotalBytes,
    string StatusMessage,
    string? ErrorDetail = null);

public sealed record UpdateWindowPayload(
    UpdateCheckState State,
    UpdateReleaseInfo? Release,
    UpdateSettings Settings,
    UpdateProgressInfo? Progress = null,
    bool FocusSettings = false,
    bool AutoStartDownload = false,
    int? AnchorX = null,
    int? AnchorY = null);
