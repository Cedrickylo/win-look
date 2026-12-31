using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Windows.Networking.Connectivity;
using WinLook.Logging;
using WinLook.Models;
using WinLook.Services;

namespace WinLook.Host.Services;

/// <summary>
/// Zero-polling background GitHub Releases checker & update coordinator for WinLook.exe.
/// Runs all network I/O asynchronously off the Win32 message thread, silently skips when offline,
/// supports ETag caching (304 Not Modified), and orchestrates SHA-256 verified auto-updates.
/// </summary>
public sealed class UpdateService : IDisposable
{
    private const string RepoOwner = "Cedrickylo";
    private const string RepoName = "win-look";
    private const string LatestReleaseApiUrl = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";

    private static readonly TimeSpan StartupCheckDelay = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan MaxTimerInterval = TimeSpan.FromHours(24);
    private static readonly TimeSpan MinTimerInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan OnlineReconnectSettleDelay = TimeSpan.FromSeconds(5);

    private static readonly string PendingUpdateCachePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WinLook",
        "pending-update.json");

    private readonly SettingsService _settings;
    private readonly UpdateInstaller _installer;
    private readonly Action<Action> _dispatchToUi;
    private readonly Action _requestHostExit;
    private readonly object _gate = new();
    private readonly string _currentVersion;
    private readonly string _userAgent;

    private Func<(int X, int Y)?>? _trayAnchorProvider;

    private Timer? _scheduleTimer;
    private CancellationTokenSource? _downloadCts;
    private bool _isEnergySaverActive;
    private bool _checkInFlight;
    private bool _downloadInFlight;
    private bool _deferredOfflineCheck;
    private bool _networkStatusHooked;
    private bool _disposed;

    private UpdateCheckState _state = UpdateCheckState.Idle;
    private UpdateReleaseInfo? _latestRelease;
    private UpdateProgressInfo? _currentProgress;
    private string? _lastNotifiedVersion;

    public string CurrentVersion => _currentVersion;

    public UpdateReleaseInfo? PendingUpdate
    {
        get
        {
            lock (_gate)
            {
                return _latestRelease is { IsUpdateAvailable: true } ? _latestRelease : null;
            }
        }
    }

    public UpdateCheckState CurrentState
    {
        get
        {
            lock (_gate) return _state;
        }
    }

    public event EventHandler? StateChanged;
    public event EventHandler<(UpdateReleaseInfo Release, UpdateNotificationMode Mode)>? UpdateToastRequested;
    public event EventHandler<UpdateWindowPayload>? OpenUpdateWindowRequested;
    public event EventHandler<UpdateWindowPayload>? UpdatePayloadChanged;

    public UpdateService(
        SettingsService settings,
        UpdateInstaller installer,
        Action<Action> dispatchToUi,
        Action requestHostExit)
    {
        _settings = settings;
        _installer = installer;
        _dispatchToUi = dispatchToUi;
        _requestHostExit = requestHostExit;
        _currentVersion = ReadCurrentVersion();
        _userAgent = $"WinLook/{_currentVersion}";
    }

    public void SetTrayAnchorProvider(Func<(int X, int Y)?> provider)
    {
        _trayAnchorProvider = provider;
    }

    public void Start()
    {
        _ = Task.Delay(5000).ContinueWith(_ => UpdateInstaller.CleanupStaleUpdates(), TaskScheduler.Default);

        LoadCachedPendingUpdate();

        lock (_gate)
        {
            if (_disposed) return;
        }

        if (_settings.GetAutoUpdateEnabled())
        {
            ArmTimer(StartupCheckDelay);
        }
    }

    public void SetEnergySaverActive(bool isActive)
    {
        bool shouldResumeDeferred = false;
        lock (_gate)
        {
            bool wasActive = _isEnergySaverActive;
            _isEnergySaverActive = isActive;
            if (wasActive && !isActive && _settings.GetAutoUpdateEnabled() && IsScheduledCheckDueLocked())
            {
                shouldResumeDeferred = true;
            }
        }

        if (shouldResumeDeferred)
        {
            _ = CheckForUpdatesAsync(isManual: false, openWindow: false);
        }
    }

    public void SetAutoCheckSchedule(bool enabled, int? intervalDays = null)
    {
        _settings.SetAutoUpdateEnabled(enabled);
        if (intervalDays.HasValue)
        {
            _settings.SetUpdateCheckIntervalDays(intervalDays.Value);
        }

        ApplyScheduleChange();
    }

    public void SetNotificationMode(UpdateNotificationMode mode)
    {
        _settings.SetUpdateNotificationMode(mode);
        RaiseStateAndPayloadChanged();
    }

    public void ApplySettings(UpdateSettings newSettings)
    {
        _settings.ApplyUpdateSettings(newSettings);
        ApplyScheduleChange();
    }

    public void OpenUpdateWindow(
        bool focusSettings = false,
        bool triggerCheckIfIdle = false,
        bool autoStartDownload = false,
        int? anchorX = null,
        int? anchorY = null)
    {
        bool shouldCheck = false;
        UpdateWindowPayload payload;

        if (anchorX is null || anchorY is null)
        {
            var resolvedAnchor = _trayAnchorProvider?.Invoke();
            if (resolvedAnchor is { } pt)
            {
                anchorX ??= pt.X;
                anchorY ??= pt.Y;
            }
        }

        lock (_gate)
        {
            if (triggerCheckIfIdle && !_checkInFlight && !_downloadInFlight && !autoStartDownload)
            {
                shouldCheck = true;
                _state = UpdateCheckState.Checking;
                _currentProgress = new UpdateProgressInfo(UpdateCheckState.Checking, 0, 0, 0, "Checking GitHub Releases...");
            }

            payload = BuildPayloadLocked(focusSettings, autoStartDownload, anchorX, anchorY);
        }

        _dispatchToUi(() => OpenUpdateWindowRequested?.Invoke(this, payload));

        if (autoStartDownload)
        {
            StartDownloadAndInstall();
        }
        else if (shouldCheck)
        {
            _ = CheckForUpdatesAsync(isManual: true, openWindow: false);
        }
    }

    public void CheckForUpdatesManual(int? anchorX = null, int? anchorY = null)
    {
        OpenUpdateWindow(focusSettings: false, triggerCheckIfIdle: true, anchorX: anchorX, anchorY: anchorY);
    }

    public void SkipVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return;
        _settings.SetSkippedUpdateVersion(version);
        RaiseStateAndPayloadChanged();
    }

    public void StartDownloadAndInstall()
    {
        UpdateReleaseInfo? release;
        CancellationTokenSource cts;

        lock (_gate)
        {
            if (_disposed || _downloadInFlight) return;
            release = _latestRelease;
            if (release is null || !release.IsUpdateAvailable) return;

            _downloadInFlight = true;
            _downloadCts?.Dispose();
            _downloadCts = new CancellationTokenSource();
            cts = _downloadCts;
            _state = UpdateCheckState.Downloading;
            _currentProgress = new UpdateProgressInfo(UpdateCheckState.Downloading, 0, 0, release.AssetSizeBytes, "Preparing download...");
        }

        RaiseStateAndPayloadChanged();

        _ = Task.Run(async () =>
        {
            try
            {
                var (launched, error) = await _installer.DownloadAndInstallAsync(
                    release,
                    _userAgent,
                    ReportDownloadProgress,
                    _requestHostExit,
                    cts.Token).ConfigureAwait(false);

                if (!launched)
                {
                    lock (_gate)
                    {
                        _downloadInFlight = false;
                        _state = UpdateCheckState.Error;
                        _currentProgress = new UpdateProgressInfo(
                            UpdateCheckState.Error,
                            0,
                            0,
                            release.AssetSizeBytes,
                            "Update failed.",
                            error ?? "Unknown update error.");
                    }
                    RaiseStateAndPayloadChanged();
                }
            }
            catch (OperationCanceledException)
            {
                lock (_gate)
                {
                    _downloadInFlight = false;
                    _state = _latestRelease is { IsUpdateAvailable: true }
                        ? UpdateCheckState.UpdateAvailable
                        : UpdateCheckState.Idle;
                    _currentProgress = null;
                }
                RaiseStateAndPayloadChanged();
            }
            catch (Exception ex)
            {
                CrashLogger.Log("UpdateService.Download", ex);
                lock (_gate)
                {
                    _downloadInFlight = false;
                    _state = UpdateCheckState.Error;
                    _currentProgress = new UpdateProgressInfo(
                        UpdateCheckState.Error,
                        0,
                        0,
                        release.AssetSizeBytes,
                        "Update failed.",
                        ex.Message);
                }
                RaiseStateAndPayloadChanged();
            }
            finally
            {
                lock (_gate)
                {
                    if (_downloadCts == cts)
                    {
                        _downloadCts = null;
                    }
                }
                cts.Dispose();
                ResourceOptimizer.TrimMemoryToIdleBaseline();
            }
        });
    }

    public void CancelDownload()
    {
        lock (_gate)
        {
            try
            {
                _downloadCts?.Cancel();
            }
            catch
            {
                // Ignore if already disposed.
            }
        }
    }

    public async Task CheckForUpdatesAsync(bool isManual, bool openWindow)
    {
        bool offlineManual = false;

        lock (_gate)
        {
            if (_disposed || _checkInFlight || _downloadInFlight)
            {
                return;
            }

            if (!isManual && (!_settings.GetAutoUpdateEnabled() || _isEnergySaverActive))
            {
                return;
            }

            if (!IsInternetAvailable())
            {
                if (isManual)
                {
                    offlineManual = true;
                    _state = UpdateCheckState.Offline;
                    _currentProgress = new UpdateProgressInfo(
                        UpdateCheckState.Offline,
                        0,
                        0,
                        0,
                        "You're offline. Connect to the internet to check for updates.");
                }
                else
                {
                    _deferredOfflineCheck = true;
                    HookNetworkStatusChangedLocked();
                    RescheduleTimerLocked();
                    return;
                }
            }
            else
            {
                _checkInFlight = true;
                _deferredOfflineCheck = false;
                UnhookNetworkStatusChangedLocked();
                if (isManual)
                {
                    _state = UpdateCheckState.Checking;
                    _currentProgress = new UpdateProgressInfo(UpdateCheckState.Checking, 0, 0, 0, "Checking GitHub Releases...");
                }
            }
        }

        if (offlineManual)
        {
            RaiseStateAndPayloadChanged();
            if (openWindow)
            {
                OpenUpdateWindow();
            }
            return;
        }

        if (isManual)
        {
            RaiseStateAndPayloadChanged();
        }

        try
        {
            await ExecuteGitHubCheckAsync(isManual, openWindow).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _checkInFlight = false;
                RescheduleTimerLocked();
            }

            ResourceOptimizer.TrimMemoryToIdleBaseline();
        }
    }

    private async Task ExecuteGitHubCheckAsync(bool isManual, bool openWindow)
    {
        try
        {
            using var handler = new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(1),
                AutomaticDecompression = DecompressionMethods.All,
            };
            using var http = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(15),
            };

            using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApiUrl);
            request.Headers.UserAgent.ParseAdd(_userAgent);
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");

            // Use conditional ETag caching for background checks so 304 Not Modified costs zero rate limit.
            if (!isManual)
            {
                string? etag = _settings.GetLastReleaseETag();
                if (!string.IsNullOrWhiteSpace(etag))
                {
                    request.Headers.TryAddWithoutValidation("If-None-Match", etag);
                }
            }

            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                _settings.SetLastUpdateCheckUtc(DateTimeOffset.UtcNow);
                RaiseStateAndPayloadChanged();
                return;
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                _settings.SetLastUpdateCheckUtc(DateTimeOffset.UtcNow);
                SetUpToDateState(isManual, openWindow, "No published releases found yet.");
                return;
            }

            if (!response.IsSuccessStatusCode)
            {
                if (isManual)
                {
                    string reason = response.StatusCode == HttpStatusCode.Forbidden
                        ? "GitHub API rate limit reached. Please try again later."
                        : $"GitHub returned HTTP {(int)response.StatusCode}.";
                    SetErrorState(reason);
                }
                return;
            }

            if (response.Headers.ETag is not null)
            {
                _settings.SetLastReleaseETag(response.Headers.ETag.Tag);
            }

            await using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            var ghRelease = await JsonSerializer.DeserializeAsync(stream, GitHubReleaseJsonContext.Default.GitHubReleaseDto).ConfigureAwait(false);

            _settings.SetLastUpdateCheckUtc(DateTimeOffset.UtcNow);

            if (ghRelease is null || ghRelease.Draft || ghRelease.Prerelease || string.IsNullOrWhiteSpace(ghRelease.TagName))
            {
                SetUpToDateState(isManual, openWindow, $"You're on the latest version (v{_currentVersion}).");
                return;
            }

            string latestVersion = NormalizeVersion(ghRelease.TagName);
            bool isNewer = IsNewerVersion(latestVersion, _currentVersion);
            bool isPortable = UpdateInstaller.IsPortableInstallation();

            var (asset, checksumsAsset) = SelectReleaseAssets(ghRelease.Assets, isPortable);

            var releaseInfo = new UpdateReleaseInfo(
                CurrentVersion: _currentVersion,
                LatestVersion: latestVersion,
                TagName: ghRelease.TagName,
                Title: string.IsNullOrWhiteSpace(ghRelease.Name) ? $"WinLook {ghRelease.TagName}" : ghRelease.Name,
                ReleaseNotesMarkdown: ghRelease.Body ?? string.Empty,
                HtmlUrl: string.IsNullOrWhiteSpace(ghRelease.HtmlUrl)
                    ? $"https://github.com/{RepoOwner}/{RepoName}/releases/latest"
                    : ghRelease.HtmlUrl,
                PublishedAtUtc: ghRelease.PublishedAt ?? DateTimeOffset.UtcNow,
                AssetName: asset?.Name ?? string.Empty,
                AssetDownloadUrl: asset?.BrowserDownloadUrl ?? string.Empty,
                AssetSizeBytes: asset?.Size ?? 0,
                ChecksumsDownloadUrl: checksumsAsset?.BrowserDownloadUrl,
                IsPortableMode: isPortable,
                IsUpdateAvailable: isNewer);

            bool shouldToast = false;
            UpdateNotificationMode toastMode = _settings.GetUpdateNotificationMode();

            lock (_gate)
            {
                _latestRelease = releaseInfo;
                if (isNewer)
                {
                    _state = UpdateCheckState.UpdateAvailable;
                    _currentProgress = null;

                    string? skipped = _settings.GetSkippedUpdateVersion();
                    bool isSkipped = !string.IsNullOrEmpty(skipped)
                        && skipped.Equals(latestVersion, StringComparison.OrdinalIgnoreCase);

                    if (!isManual && !isSkipped && toastMode != UpdateNotificationMode.Off
                        && !string.Equals(_lastNotifiedVersion, latestVersion, StringComparison.OrdinalIgnoreCase))
                    {
                        _lastNotifiedVersion = latestVersion;
                        shouldToast = true;
                    }
                }
                else
                {
                    _state = UpdateCheckState.UpToDate;
                    _currentProgress = new UpdateProgressInfo(
                        UpdateCheckState.UpToDate,
                        0,
                        0,
                        0,
                        $"WinLook v{_currentVersion} is up to date.");
                }
            }

            if (isNewer)
            {
                SaveCachedPendingUpdate(releaseInfo);
            }
            else
            {
                ClearCachedPendingUpdate();
            }

            RaiseStateAndPayloadChanged();

            if (openWindow)
            {
                OpenUpdateWindow();
            }

            if (shouldToast)
            {
                _dispatchToUi(() => UpdateToastRequested?.Invoke(this, (releaseInfo, toastMode)));
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            // Never surface errors on background checks; offline/transient drops fail silently.
            if (isManual)
            {
                if (!IsInternetAvailable())
                {
                    lock (_gate)
                    {
                        _state = UpdateCheckState.Offline;
                        _currentProgress = new UpdateProgressInfo(
                            UpdateCheckState.Offline,
                            0,
                            0,
                            0,
                            "You're offline. Connect to the internet to check for updates.");
                    }
                    RaiseStateAndPayloadChanged();
                }
                else
                {
                    SetErrorState("Could not reach GitHub Releases. Please check your connection and try again.");
                }
            }
        }
        catch (Exception ex)
        {
            CrashLogger.Log("UpdateService.Check", ex);
            if (isManual)
            {
                SetErrorState("Unable to check for updates right now.");
            }
        }
    }

    private void SetUpToDateState(bool isManual, bool openWindow, string message)
    {
        lock (_gate)
        {
            _state = UpdateCheckState.UpToDate;
            _currentProgress = new UpdateProgressInfo(UpdateCheckState.UpToDate, 0, 0, 0, message);
        }

        if (isManual)
        {
            RaiseStateAndPayloadChanged();
            if (openWindow)
            {
                OpenUpdateWindow();
            }
        }
    }

    private void SetErrorState(string message)
    {
        lock (_gate)
        {
            _state = UpdateCheckState.Error;
            _currentProgress = new UpdateProgressInfo(UpdateCheckState.Error, 0, 0, 0, message, message);
        }
        RaiseStateAndPayloadChanged();
    }

    private void ReportDownloadProgress(UpdateProgressInfo progress)
    {
        lock (_gate)
        {
            _state = progress.State;
            _currentProgress = progress;
        }
        RaiseStateAndPayloadChanged();
    }

    private void ApplyScheduleChange()
    {
        lock (_gate)
        {
            if (!_settings.GetAutoUpdateEnabled())
            {
                _deferredOfflineCheck = false;
                UnhookNetworkStatusChangedLocked();
            }
            RescheduleTimerLocked();
        }
        RaiseStateAndPayloadChanged();
    }

    private void OnScheduleTimerFired(object? state)
    {
        bool isDue;
        lock (_gate)
        {
            if (_disposed || !_settings.GetAutoUpdateEnabled()) return;
            isDue = IsScheduledCheckDueLocked();
            if (!isDue)
            {
                RescheduleTimerLocked();
                return;
            }
        }

        _ = CheckForUpdatesAsync(isManual: false, openWindow: false);
    }

    private bool IsScheduledCheckDueLocked()
    {
        var lastCheck = _settings.GetLastUpdateCheckUtc();
        if (lastCheck is null) return true;

        int intervalDays = _settings.GetUpdateCheckIntervalDays();
        return DateTimeOffset.UtcNow - lastCheck.Value >= TimeSpan.FromDays(intervalDays);
    }

    private void RescheduleTimerLocked()
    {
        var oldTimer = Interlocked.Exchange(ref _scheduleTimer, null);
        oldTimer?.Dispose();

        if (_disposed || !_settings.GetAutoUpdateEnabled()) return;

        var lastCheck = _settings.GetLastUpdateCheckUtc();
        int intervalDays = _settings.GetUpdateCheckIntervalDays();
        TimeSpan delay;

        if (lastCheck is null)
        {
            delay = TimeSpan.FromDays(intervalDays);
        }
        else
        {
            var nextDue = lastCheck.Value + TimeSpan.FromDays(intervalDays);
            delay = nextDue - DateTimeOffset.UtcNow;
            if (delay < MinTimerInterval)
            {
                delay = _deferredOfflineCheck ? TimeSpan.FromMinutes(30) : MinTimerInterval;
            }
        }

        if (delay > MaxTimerInterval)
        {
            delay = MaxTimerInterval;
        }

        _scheduleTimer = new Timer(OnScheduleTimerFired, null, delay, Timeout.InfiniteTimeSpan);
    }

    private void ArmTimer(TimeSpan delay)
    {
        lock (_gate)
        {
            var oldTimer = Interlocked.Exchange(ref _scheduleTimer, null);
            oldTimer?.Dispose();
            if (_disposed || !_settings.GetAutoUpdateEnabled()) return;
            _scheduleTimer = new Timer(OnScheduleTimerFired, null, delay, Timeout.InfiniteTimeSpan);
        }
    }

    private void HookNetworkStatusChangedLocked()
    {
        if (_networkStatusHooked || _disposed) return;
        try
        {
            NetworkInformation.NetworkStatusChanged += OnNetworkStatusChanged;
            _networkStatusHooked = true;
        }
        catch
        {
            // Ignore if WinRT NetworkInformation event is unavailable.
        }
    }

    private void UnhookNetworkStatusChangedLocked()
    {
        if (!_networkStatusHooked) return;
        try
        {
            NetworkInformation.NetworkStatusChanged -= OnNetworkStatusChanged;
        }
        catch
        {
            // Ignore cleanup errors.
        }
        _networkStatusHooked = false;
    }

    private void OnNetworkStatusChanged(object? sender)
    {
        bool shouldTrigger = false;
        lock (_gate)
        {
            if (_disposed || !_deferredOfflineCheck || !_settings.GetAutoUpdateEnabled()) return;
            if (IsInternetAvailable())
            {
                _deferredOfflineCheck = false;
                UnhookNetworkStatusChangedLocked();
                shouldTrigger = true;
            }
        }

        if (shouldTrigger)
        {
            _ = Task.Delay(OnlineReconnectSettleDelay).ContinueWith(
                _ => CheckForUpdatesAsync(isManual: false, openWindow: false),
                TaskScheduler.Default);
        }
    }

    private UpdateWindowPayload BuildPayloadLocked(
        bool focusSettings = false,
        bool autoStartDownload = false,
        int? anchorX = null,
        int? anchorY = null) => new(
        State: _state,
        Release: _latestRelease,
        Settings: _settings.GetUpdateSettings(),
        Progress: _currentProgress,
        FocusSettings: focusSettings,
        AutoStartDownload: autoStartDownload,
        AnchorX: anchorX,
        AnchorY: anchorY);

    private void LoadCachedPendingUpdate()
    {
        try
        {
            if (!File.Exists(PendingUpdateCachePath)) return;

            byte[] bytes = File.ReadAllBytes(PendingUpdateCachePath);
            var cached = JsonSerializer.Deserialize(bytes, GitHubReleaseJsonContext.Default.UpdateReleaseInfo);
            if (cached is null || string.IsNullOrWhiteSpace(cached.LatestVersion))
            {
                ClearCachedPendingUpdate();
                return;
            }

            if (!IsNewerVersion(cached.LatestVersion, _currentVersion))
            {
                ClearCachedPendingUpdate();
                return;
            }

            bool isPortable = UpdateInstaller.IsPortableInstallation();
            var hydrated = cached with
            {
                CurrentVersion = _currentVersion,
                IsPortableMode = isPortable,
                IsUpdateAvailable = true,
            };

            lock (_gate)
            {
                if (_latestRelease is null)
                {
                    _latestRelease = hydrated;
                    _state = UpdateCheckState.UpdateAvailable;
                }
            }

            RaiseStateAndPayloadChanged();
        }
        catch (Exception ex)
        {
            CrashLogger.Log("UpdateService.LoadCache", ex);
            ClearCachedPendingUpdate();
        }
    }

    private static void SaveCachedPendingUpdate(UpdateReleaseInfo release)
    {
        try
        {
            string? dir = Path.GetDirectoryName(PendingUpdateCachePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            byte[] json = JsonSerializer.SerializeToUtf8Bytes(release, GitHubReleaseJsonContext.Default.UpdateReleaseInfo);
            string tempPath = PendingUpdateCachePath + ".tmp";
            File.WriteAllBytes(tempPath, json);
            File.Move(tempPath, PendingUpdateCachePath, overwrite: true);
        }
        catch (Exception ex)
        {
            CrashLogger.Log("UpdateService.SaveCache", ex);
        }
    }

    private static void ClearCachedPendingUpdate()
    {
        try
        {
            if (File.Exists(PendingUpdateCachePath))
            {
                File.Delete(PendingUpdateCachePath);
            }
        }
        catch
        {
            // Ignore best-effort cache cleanup failure.
        }
    }

    private void RaiseStateAndPayloadChanged()
    {
        UpdateWindowPayload payload;
        lock (_gate)
        {
            payload = BuildPayloadLocked();
        }

        _dispatchToUi(() =>
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
            UpdatePayloadChanged?.Invoke(this, payload);
        });
    }

    private static bool IsInternetAvailable()
    {
        try
        {
            var profile = NetworkInformation.GetInternetConnectionProfile();
            if (profile is not null)
            {
                return profile.GetNetworkConnectivityLevel() == NetworkConnectivityLevel.InternetAccess;
            }
            return false;
        }
        catch
        {
            try
            {
                return NetworkInterface.GetIsNetworkAvailable();
            }
            catch
            {
                return false;
            }
        }
    }

    private static (GitHubAssetDto? Asset, GitHubAssetDto? Checksums) SelectReleaseAssets(
        List<GitHubAssetDto>? assets,
        bool isPortable)
    {
        if (assets is null || assets.Count == 0) return (null, null);

        string archToken = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";

        GitHubAssetDto? checksums = assets.FirstOrDefault(a =>
            string.Equals(a.Name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase));

        GitHubAssetDto? target;
        if (isPortable)
        {
            target = assets.FirstOrDefault(a =>
                !string.IsNullOrEmpty(a.Name)
                && a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                && a.Name.Contains("portable", StringComparison.OrdinalIgnoreCase)
                && a.Name.Contains(archToken, StringComparison.OrdinalIgnoreCase))
                ?? assets.FirstOrDefault(a =>
                    !string.IsNullOrEmpty(a.Name)
                    && a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                    && a.Name.Contains(archToken, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            // In-app updates run while online, so prefer the compact online installer over the large offline bundle.
            target = assets.FirstOrDefault(a =>
                !string.IsNullOrEmpty(a.Name)
                && a.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                && a.Name.Contains("Setup", StringComparison.OrdinalIgnoreCase)
                && a.Name.Contains(archToken, StringComparison.OrdinalIgnoreCase)
                && !a.Name.Contains("offline", StringComparison.OrdinalIgnoreCase))
                ?? assets.FirstOrDefault(a =>
                    !string.IsNullOrEmpty(a.Name)
                    && a.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    && a.Name.Contains(archToken, StringComparison.OrdinalIgnoreCase)
                    && !a.Name.Contains("offline", StringComparison.OrdinalIgnoreCase))
                ?? assets.FirstOrDefault(a =>
                    !string.IsNullOrEmpty(a.Name)
                    && a.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    && a.Name.Contains(archToken, StringComparison.OrdinalIgnoreCase));
        }

        return (target, checksums);
    }

    private static string ReadCurrentVersion()
    {
        var asm = typeof(UpdateService).Assembly;
        string? infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer))
        {
            int plusIdx = infoVer.IndexOf('+');
            return NormalizeVersion(plusIdx >= 0 ? infoVer[..plusIdx] : infoVer);
        }

        var v = asm.GetName().Version;
        return v is not null ? $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}" : "1.0.0";
    }

    public static string NormalizeVersion(string raw)
    {
        string trimmed = raw.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V'))
        {
            trimmed = trimmed[1..];
        }
        int plusIdx = trimmed.IndexOf('+');
        if (plusIdx >= 0)
        {
            trimmed = trimmed[..plusIdx];
        }
        return trimmed;
    }

    public static bool IsNewerVersion(string latestRaw, string currentRaw)
    {
        string latest = NormalizeVersion(latestRaw);
        string current = NormalizeVersion(currentRaw);

        ParseSemVer(latest, out var latestCore, out string? latestPre);
        ParseSemVer(current, out var currentCore, out string? currentPre);

        int coreCmp = latestCore.CompareTo(currentCore);
        if (coreCmp != 0) return coreCmp > 0;

        // Same numeric core: stable (no prerelease) is newer than prerelease.
        if (string.IsNullOrEmpty(latestPre) && !string.IsNullOrEmpty(currentPre)) return true;
        if (!string.IsNullOrEmpty(latestPre) && string.IsNullOrEmpty(currentPre)) return false;
        if (string.IsNullOrEmpty(latestPre) && string.IsNullOrEmpty(currentPre)) return false;

        return string.Compare(latestPre, currentPre, StringComparison.OrdinalIgnoreCase) > 0;
    }

    private static void ParseSemVer(string version, out Version core, out string? prerelease)
    {
        int dashIdx = version.IndexOf('-');
        string numericPart = dashIdx >= 0 ? version[..dashIdx] : version;
        prerelease = dashIdx >= 0 ? version[(dashIdx + 1)..] : null;

        string[] parts = numericPart.Split('.');
        int major = parts.Length > 0 && int.TryParse(parts[0], out int m) ? m : 0;
        int minor = parts.Length > 1 && int.TryParse(parts[1], out int mi) ? mi : 0;
        int patch = parts.Length > 2 && int.TryParse(parts[2], out int p) ? p : 0;
        core = new Version(major, minor, patch);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            UnhookNetworkStatusChangedLocked();
            try { _downloadCts?.Cancel(); } catch { }
        }

        var timer = Interlocked.Exchange(ref _scheduleTimer, null);
        timer?.Dispose();
    }
}

internal sealed class GitHubReleaseDto
{
    [JsonPropertyName("tag_name")]
    public string? TagName { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("body")]
    public string? Body { get; set; }

    [JsonPropertyName("html_url")]
    public string? HtmlUrl { get; set; }

    [JsonPropertyName("draft")]
    public bool Draft { get; set; }

    [JsonPropertyName("prerelease")]
    public bool Prerelease { get; set; }

    [JsonPropertyName("published_at")]
    public DateTimeOffset? PublishedAt { get; set; }

    [JsonPropertyName("assets")]
    public List<GitHubAssetDto>? Assets { get; set; }
}

internal sealed class GitHubAssetDto
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("browser_download_url")]
    public string? BrowserDownloadUrl { get; set; }
}

[JsonSerializable(typeof(GitHubReleaseDto))]
[JsonSerializable(typeof(UpdateReleaseInfo))]
internal sealed partial class GitHubReleaseJsonContext : JsonSerializerContext
{
}
