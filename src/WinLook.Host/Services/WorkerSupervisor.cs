using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using WinLook.Host.Interop;
using WinLook.Interop;
using WinLook.Ipc;
using WinLook.Logging;
using WinLook.Models;
using WinLook.Services;

namespace WinLook.Host.Services;

/// <summary>
/// Supervises the isolated WinLook.Preview.exe worker process:
/// - Places it in a Win32 Job Object (JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE) to prevent orphans.
/// - Zero-polling exit detection via Process.EnableRaisingEvents.
/// - Exponential backoff crash recovery (250ms, 1s, 3s, 10s) with 5-crashes-in-60s breaker.
/// - Suspend-only pause via IPC Suspend + NtSuspendProcess when Quick Preview is toggled off.
/// </summary>
public sealed class WorkerSupervisor : IDisposable
{
    private const string WorkerExeName = "WinLook.Preview.exe";
    private const int CrashWindowSeconds = 60;
    private const int MaxCrashesInWindow = 5;
    private static readonly int[] BackoffDelaysMs = [250, 1000, 3000, 10000];

    private readonly SettingsService _settings;
    private readonly Action<Action> _dispatchToUi;
    private readonly object _gate = new();
    private readonly Queue<DateTimeOffset> _crashTimestamps = new();
    private readonly nint _jobHandle;

    private Process? _workerProcess;
    private int _workerPid;
    private NamedPipeServerStream? _pipeServer;
    private CancellationTokenSource? _ipcCts;
    private SemaphoreSlim _writeLock = new(1, 1);

    private bool _desiredEnabled;
    private bool _isSuspended;
    private bool _isUiOnlyWorker;
    private bool _resumedForAuxUi;
    private bool _workerReady;
    private bool _updateWindowOpen;
    private bool _aboutWindowOpen;
    private readonly Queue<HostToWorkerMessage> _pendingUiCommands = new();
    private bool _isEnergySaverActive;
    private bool _shuttingDown;
    private bool _disposed;
    private int _consecutiveCrashes;
    private WorkerStatus _status = WorkerStatus.Stopped;

    private bool HasOpenAuxiliaryWindowLocked => _updateWindowOpen || _aboutWindowOpen;

    public WorkerStatus Status
    {
        get
        {
            lock (_gate) return _status;
        }
    }

    public bool IsQuickPreviewEnabled
    {
        get
        {
            lock (_gate) return _desiredEnabled;
        }
    }

    public event EventHandler<WorkerStatus>? StatusChanged;
    public event EventHandler? UpdateCheckRequested;
    public event EventHandler? StartDownloadRequested;
    public event EventHandler? CancelDownloadRequested;
    public event EventHandler<string>? SkipVersionRequested;
    public event EventHandler<UpdateSettings>? UpdateSettingsChanged;
    public event EventHandler<string>? ToastActionInvoked;
    public event EventHandler? OpenUpdateWindowFromWorkerRequested;

    public WorkerSupervisor(SettingsService settings, Action<Action> dispatchToUi)
    {
        _settings = settings;
        _dispatchToUi = dispatchToUi;
        _desiredEnabled = settings.GetQuickPreviewEnabled();
        _jobHandle = CreateKillOnCloseJob();
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_shuttingDown || _disposed) return;
        }

        if (_desiredEnabled)
        {
            StartWorkerAndPipe();
        }
        else
        {
            SetStatus(WorkerStatus.Stopped);
        }
    }

    public void SetQuickPreviewEnabled(bool enabled)
    {
        _settings.SetQuickPreviewEnabled(enabled);

        bool startFresh = false;
        bool shouldResume = false;
        bool shouldSuspend = false;

        lock (_gate)
        {
            if (_desiredEnabled == enabled && _status is not WorkerStatus.CrashedPaused)
            {
                return;
            }

            _desiredEnabled = enabled;

            if (enabled)
            {
                if (_isSuspended && _workerProcess is { HasExited: false })
                {
                    shouldResume = true;
                }
                else if ((_isUiOnlyWorker || _resumedForAuxUi) && _workerProcess is { HasExited: false })
                {
                    _isUiOnlyWorker = false;
                    _resumedForAuxUi = false;
                    shouldResume = true;
                }
                else
                {
                    _crashTimestamps.Clear();
                    _consecutiveCrashes = 0;
                    _isUiOnlyWorker = false;
                    _resumedForAuxUi = false;
                    startFresh = true;
                }
            }
            else
            {
                if (_workerProcess is { HasExited: false } && !_isSuspended)
                {
                    if (HasOpenAuxiliaryWindowLocked)
                    {
                        _resumedForAuxUi = true;
                        SetStatusLocked(WorkerStatus.Stopped);
                    }
                    else
                    {
                        shouldSuspend = true;
                    }
                }
                else
                {
                    SetStatusLocked(WorkerStatus.Stopped);
                }
            }
        }

        if (shouldResume)
        {
            ResumeWorker();
        }
        else if (startFresh)
        {
            StartWorkerAndPipe();
        }
        else if (shouldSuspend)
        {
            _ = RequestSuspendAsync();
        }
    }

    public void RestartWorker()
    {
        lock (_gate)
        {
            _desiredEnabled = true;
            _crashTimestamps.Clear();
            _consecutiveCrashes = 0;
            _isSuspended = false;
        }

        _settings.SetQuickPreviewEnabled(true);
        KillCurrentWorkerQuietly();
        StartWorkerAndPipe();
    }

    public void PushSettings()
    {
        var settings = _settings.GetQuickLookSettings();
        _ = SendHostCommandAsync(new HostToWorkerMessage(HostCommandType.SetSettings, settings));
    }

    public void NotifyAppearanceChanged()
    {
        bool suspended;
        lock (_gate) suspended = _isSuspended;
        if (suspended) return;

        _ = SendHostCommandAsync(new HostToWorkerMessage(HostCommandType.AppearanceChanged));
    }

    public void NotifyEnergySaverChanged(bool isActive)
    {
        bool suspended;
        lock (_gate)
        {
            _isEnergySaverActive = isActive;
            suspended = _isSuspended;
        }
        if (suspended) return;

        _ = SendHostCommandAsync(new HostToWorkerMessage(HostCommandType.EnergySaverChanged, BoolValue: isActive));
    }

    public void SendShowUpdateToast(UpdateReleaseInfo release, UpdateNotificationMode mode)
    {
        var payload = new UpdateWindowPayload(
            State: UpdateCheckState.UpdateAvailable,
            Release: release,
            Settings: _settings.GetUpdateSettings());
        DispatchAuxiliaryUiCommand(new HostToWorkerMessage(
            HostCommandType.ShowUpdateToast,
            UpdatePayload: payload,
            NotificationMode: mode),
            opensUpdateWindow: false,
            opensAboutWindow: false);
    }

    public void SendOpenUpdateWindow(UpdateWindowPayload payload)
    {
        DispatchAuxiliaryUiCommand(new HostToWorkerMessage(
            HostCommandType.OpenUpdateWindow,
            UpdatePayload: payload),
            opensUpdateWindow: true,
            opensAboutWindow: false);
    }

    public void SendOpenAboutWindow(AboutWindowPayload payload)
    {
        DispatchAuxiliaryUiCommand(new HostToWorkerMessage(
            HostCommandType.OpenAboutWindow,
            AboutPayload: payload),
            opensUpdateWindow: false,
            opensAboutWindow: true);
    }

    public void SendUpdateStateChanged(UpdateWindowPayload payload)
    {
        bool canDeliver;
        lock (_gate)
        {
            canDeliver = !_shuttingDown && !_disposed && !_isSuspended && _workerReady && _pipeServer is { IsConnected: true };
        }

        if (canDeliver)
        {
            _ = SendHostCommandAsync(new HostToWorkerMessage(
                HostCommandType.UpdateStateChanged,
                UpdatePayload: payload));
        }
    }

    private void DispatchAuxiliaryUiCommand(
        HostToWorkerMessage message,
        bool opensUpdateWindow,
        bool opensAboutWindow)
    {
        bool sendNow = false;
        bool startUiOnly = false;
        bool resumeKernelOnly = false;
        int workerPid = 0;
        bool opensWindow = opensUpdateWindow || opensAboutWindow;

        lock (_gate)
        {
            if (_shuttingDown || _disposed) return;

            if (opensUpdateWindow)
            {
                _updateWindowOpen = true;
            }
            if (opensAboutWindow)
            {
                _aboutWindowOpen = true;
            }

            workerPid = _workerPid;

            if (_workerProcess is { HasExited: false })
            {
                if (_isSuspended)
                {
                    _resumedForAuxUi = true;
                    resumeKernelOnly = true;
                }
                else if (_workerReady && _pipeServer is { IsConnected: true })
                {
                    sendNow = true;
                }
                else
                {
                    _pendingUiCommands.Enqueue(message);
                }
            }
            else
            {
                _crashTimestamps.Clear();
                _consecutiveCrashes = 0;
                _isUiOnlyWorker = !_desiredEnabled;
                _pendingUiCommands.Enqueue(message);
                startUiOnly = true;
            }
        }

        if (opensWindow)
        {
            HostNativeMethods.AllowSetForegroundWindow(workerPid > 0 ? (uint)workerPid : HostNativeMethods.ASFW_ANY);
        }

        if (resumeKernelOnly)
        {
            if (ResumeWorkerKernelOnly())
            {
                _ = SendHostCommandAsync(message);
            }
        }
        else if (sendNow)
        {
            _ = SendHostCommandAsync(message);
        }
        else if (startUiOnly)
        {
            StartWorkerAndPipe(uiOnly: !_desiredEnabled);
        }
    }

    private void StartWorkerAndPipe(bool uiOnly = false)
    {
        string workerPath = Path.Combine(AppContext.BaseDirectory, WorkerExeName);
        if (!File.Exists(workerPath))
        {
            CrashLogger.LogMessage("WorkerSupervisor", $"Worker executable not found: {workerPath}");
            SetStatus(WorkerStatus.CrashedPaused);
            return;
        }

        StopIpcServer();
        var cts = new CancellationTokenSource();

        NamedPipeServerStream? pipe = null;
        try
        {
            pipe = new NamedPipeServerStream(
                IpcProtocol.PipeName,
                PipeDirection.InOut,
                maxNumberOfServerInstances: 1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        }
        catch (Exception ex)
        {
            CrashLogger.Log("WorkerSupervisor.PipeCreate", ex);
            cts.Dispose();
            ScheduleCrashRecovery(-1);
            return;
        }

        lock (_gate)
        {
            if (_shuttingDown || _disposed)
            {
                pipe.Dispose();
                cts.Dispose();
                return;
            }

            _pipeServer = pipe;
            _ipcCts = cts;
            _isSuspended = false;
            _workerReady = false;
            _isUiOnlyWorker = uiOnly;
            if (!uiOnly)
            {
                SetStatusLocked(WorkerStatus.Starting);
            }
        }

        _ = RunPipeServerLoopAsync(pipe, cts.Token);

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = workerPath,
                Arguments = uiOnly ? "--hosted --ui-only" : "--hosted",
                UseShellExecute = false,
                WorkingDirectory = AppContext.BaseDirectory,
            };

            var proc = Process.Start(psi);
            if (proc is null)
            {
                CrashLogger.LogMessage("WorkerSupervisor", "Process.Start returned null for WinLook.Preview.exe.");
                ScheduleCrashRecovery(-1);
                return;
            }

            proc.EnableRaisingEvents = true;
            proc.Exited += OnWorkerExited;

            if (_jobHandle != 0)
            {
                SharedNativeMethods.AssignProcessToJobObject(_jobHandle, proc.Handle);
            }

            lock (_gate)
            {
                _workerProcess = proc;
                _workerPid = proc.Id;
            }
        }
        catch (Exception ex)
        {
            CrashLogger.Log("WorkerSupervisor.Start", ex);
            ScheduleCrashRecovery(-1);
        }
    }

    private async Task RunPipeServerLoopAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        try
        {
            await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);

            // Enter the read loop immediately so the Host never blocks the Worker's Ready handshake.
            using var reader = IpcProtocol.CreateReader(pipe);
            while (!ct.IsCancellationRequested && pipe.IsConnected)
            {
                var msg = await IpcProtocol.ReadWorkerMessageAsync(reader, ct).ConfigureAwait(false);
                if (msg is null) break;

                HandleWorkerMessage(msg);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected during shutdown/restart.
        }
        catch (IOException)
        {
            // Worker exited or pipe broke; exit handler handles recovery.
        }
        catch (Exception ex)
        {
            CrashLogger.Log("WorkerSupervisor.PipeLoop", ex);
        }
    }

    private void HandleWorkerMessage(WorkerToHostMessage msg)
    {
        switch (msg.Type)
        {
            case WorkerEventType.Ready:
                List<HostToWorkerMessage>? queued = null;
                int readyWorkerPid = 0;
                bool energySaverActive;
                lock (_gate)
                {
                    _workerReady = true;
                    _consecutiveCrashes = 0;
                    readyWorkerPid = _workerPid;
                    energySaverActive = _isEnergySaverActive;
                    if (_desiredEnabled && !_isSuspended && !_isUiOnlyWorker)
                    {
                        SetStatusLocked(WorkerStatus.Running);
                    }

                    if (_pendingUiCommands.Count > 0)
                    {
                        queued = new List<HostToWorkerMessage>(_pendingUiCommands);
                        _pendingUiCommands.Clear();
                    }
                }

                if (queued is not null && queued.Any(c => c.Type is HostCommandType.OpenUpdateWindow or HostCommandType.OpenAboutWindow))
                {
                    HostNativeMethods.AllowSetForegroundWindow(readyWorkerPid > 0 ? (uint)readyWorkerPid : HostNativeMethods.ASFW_ANY);
                }

                var initialSettings = _settings.GetQuickLookSettings();
                _ = Task.Run(async () =>
                {
                    await SendHostCommandAsync(new HostToWorkerMessage(
                        HostCommandType.SetSettings,
                        initialSettings)).ConfigureAwait(false);

                    await SendHostCommandAsync(new HostToWorkerMessage(
                        HostCommandType.EnergySaverChanged,
                        BoolValue: energySaverActive)).ConfigureAwait(false);

                    if (queued is not null)
                    {
                        foreach (var cmd in queued)
                        {
                            await SendHostCommandAsync(cmd).ConfigureAwait(false);
                        }
                    }
                });
                break;

            case WorkerEventType.Suspended:
                SuspendWorkerProcessKernel();
                break;

            case WorkerEventType.Resumed:
                SetStatus(WorkerStatus.Running);
                break;

            case WorkerEventType.AlwaysOnTopChanged:
                if (msg.BoolValue is bool alwaysOnTop)
                {
                    _settings.SetAlwaysOnTop(alwaysOnTop);
                }
                break;

            case WorkerEventType.RequestUpdateCheck:
                _dispatchToUi(() => UpdateCheckRequested?.Invoke(this, EventArgs.Empty));
                break;

            case WorkerEventType.RequestStartDownload:
                _dispatchToUi(() => StartDownloadRequested?.Invoke(this, EventArgs.Empty));
                break;

            case WorkerEventType.RequestCancelDownload:
                _dispatchToUi(() => CancelDownloadRequested?.Invoke(this, EventArgs.Empty));
                break;

            case WorkerEventType.RequestSkipVersion:
                if (!string.IsNullOrWhiteSpace(msg.StringValue))
                {
                    string ver = msg.StringValue;
                    _dispatchToUi(() => SkipVersionRequested?.Invoke(this, ver));
                }
                break;

            case WorkerEventType.UpdateSettingsChanged:
                if (msg.UpdateSettings is not null)
                {
                    var updSettings = msg.UpdateSettings;
                    _dispatchToUi(() => UpdateSettingsChanged?.Invoke(this, updSettings));
                }
                break;

            case WorkerEventType.ToastActionInvoked:
                string action = msg.StringValue ?? "open";
                _dispatchToUi(() => ToastActionInvoked?.Invoke(this, action));
                break;

            case WorkerEventType.UpdateWindowClosed:
                HandleAuxiliaryWindowClosed(isUpdateWindow: true);
                break;

            case WorkerEventType.AboutWindowClosed:
                HandleAuxiliaryWindowClosed(isUpdateWindow: false);
                break;

            case WorkerEventType.RequestOpenUpdateWindow:
                _dispatchToUi(() => OpenUpdateWindowFromWorkerRequested?.Invoke(this, EventArgs.Empty));
                break;
        }
    }

    private async Task RequestSuspendAsync()
    {
        await SendHostCommandAsync(new HostToWorkerMessage(HostCommandType.Suspend)).ConfigureAwait(false);
    }

    private void SuspendWorkerProcessKernel()
    {
        int pid;
        lock (_gate)
        {
            if (_shuttingDown || _disposed || _desiredEnabled || _isSuspended)
            {
                return;
            }
            pid = _workerPid;
            if (pid <= 0) return;
        }

        nint hProc = SharedNativeMethods.OpenProcess(SharedNativeMethods.PROCESS_SUSPEND_RESUME, false, (uint)pid);
        if (hProc != 0)
        {
            try
            {
                int ntStatus = SharedNativeMethods.NtSuspendProcess(hProc);
                if (ntStatus == 0)
                {
                    lock (_gate)
                    {
                        _isSuspended = true;
                        SetStatusLocked(WorkerStatus.Suspended);
                    }
                }
                else
                {
                    CrashLogger.LogMessage("WorkerSupervisor", $"NtSuspendProcess failed with status 0x{ntStatus:X8}");
                }
            }
            finally
            {
                SharedNativeMethods.CloseHandle(hProc);
            }
        }
    }

    private void HandleAuxiliaryWindowClosed(bool isUpdateWindow)
    {
        bool shouldSuspend = false;
        bool shouldShutdownUiOnly = false;

        lock (_gate)
        {
            if (isUpdateWindow)
            {
                _updateWindowOpen = false;
            }
            else
            {
                _aboutWindowOpen = false;
            }

            if (!_desiredEnabled && !HasOpenAuxiliaryWindowLocked)
            {
                if (_isUiOnlyWorker)
                {
                    shouldShutdownUiOnly = true;
                }
                else if (_resumedForAuxUi && !_isSuspended)
                {
                    _resumedForAuxUi = false;
                    shouldSuspend = true;
                }
            }
        }

        if (shouldShutdownUiOnly)
        {
            _ = SendHostCommandAsync(new HostToWorkerMessage(HostCommandType.Shutdown));
        }
        else if (shouldSuspend)
        {
            _ = RequestSuspendAsync();
        }
    }

    private bool ResumeWorkerKernelOnly()
    {
        int pid;
        lock (_gate)
        {
            pid = _workerPid;
            if (!_isSuspended || pid <= 0) return false;
        }

        nint hProc = SharedNativeMethods.OpenProcess(SharedNativeMethods.PROCESS_SUSPEND_RESUME, false, (uint)pid);
        if (hProc == 0) return false;

        try
        {
            int ntStatus = SharedNativeMethods.NtResumeProcess(hProc);
            if (ntStatus == 0)
            {
                lock (_gate)
                {
                    _isSuspended = false;
                }
                return true;
            }
            CrashLogger.LogMessage("WorkerSupervisor", $"NtResumeProcess (UI-only) failed with status 0x{ntStatus:X8}");
            return false;
        }
        finally
        {
            SharedNativeMethods.CloseHandle(hProc);
        }
    }

    private void ResumeWorker()
    {
        bool wasSuspended;
        lock (_gate)
        {
            wasSuspended = _isSuspended;
        }

        if (wasSuspended && !ResumeWorkerKernelOnly())
        {
            return;
        }

        lock (_gate)
        {
            _isUiOnlyWorker = false;
            _resumedForAuxUi = false;
            SetStatusLocked(WorkerStatus.Running);
        }

        _ = SendHostCommandAsync(new HostToWorkerMessage(HostCommandType.Resume));
    }

    private async Task SendHostCommandAsync(HostToWorkerMessage message)
    {
        NamedPipeServerStream? pipe;
        CancellationToken ct;
        lock (_gate)
        {
            pipe = _pipeServer;
            ct = _ipcCts?.Token ?? CancellationToken.None;
        }

        if (pipe is null || !pipe.IsConnected) return;

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (pipe.IsConnected)
            {
                await IpcProtocol.WriteMessageAsync(pipe, message, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // Worker disconnected or shutting down.
        }
        catch (Exception ex)
        {
            CrashLogger.Log("WorkerSupervisor.SendHostCommand", ex);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private void OnWorkerExited(object? sender, EventArgs e)
    {
        if (sender is not Process exitedProc) return;

        int exitCode = -1;
        try { exitCode = exitedProc.ExitCode; } catch { }

        bool shouldRecover;
        lock (_gate)
        {
            if (_workerProcess != exitedProc) return;

            _workerProcess = null;
            _workerPid = 0;
            _isSuspended = false;
            _workerReady = false;
            _isUiOnlyWorker = false;
            _resumedForAuxUi = false;
            _updateWindowOpen = false;
            _aboutWindowOpen = false;
            shouldRecover = !_shuttingDown && !_disposed && _desiredEnabled;
        }

        exitedProc.Dispose();
        StopIpcServer();

        if (shouldRecover)
        {
            ScheduleCrashRecovery(exitCode);
        }
        else
        {
            SetStatus(WorkerStatus.Stopped);
        }
    }

    private void ScheduleCrashRecovery(int exitCode)
    {
        int delayMs;
        int crashCount;

        lock (_gate)
        {
            if (_shuttingDown || _disposed || !_desiredEnabled) return;

            var now = DateTimeOffset.UtcNow;
            while (_crashTimestamps.Count > 0 && (now - _crashTimestamps.Peek()).TotalSeconds > CrashWindowSeconds)
            {
                _crashTimestamps.Dequeue();
            }

            _crashTimestamps.Enqueue(now);
            crashCount = _crashTimestamps.Count;

            if (crashCount >= MaxCrashesInWindow)
            {
                SetStatusLocked(WorkerStatus.CrashedPaused);
                CrashLogger.LogMessage(
                    "WorkerSupervisor",
                    $"WinLook.Preview.exe crashed {crashCount} times in {CrashWindowSeconds}s (last exit code {exitCode}). Auto-restart paused; Keep Awake remains active.");
                return;
            }

            int backoffIndex = Math.Min(_consecutiveCrashes, BackoffDelaysMs.Length - 1);
            delayMs = BackoffDelaysMs[backoffIndex];
            _consecutiveCrashes++;
            SetStatusLocked(WorkerStatus.Starting);
        }

        CrashLogger.LogMessage(
            "WorkerSupervisor",
            $"WinLook.Preview.exe exited unexpectedly (code {exitCode}). Restarting in {delayMs}ms (attempt {crashCount}/{MaxCrashesInWindow}).");

        _ = Task.Run(async () =>
        {
            await Task.Delay(delayMs).ConfigureAwait(false);
            lock (_gate)
            {
                if (_shuttingDown || _disposed || !_desiredEnabled || _status == WorkerStatus.CrashedPaused)
                {
                    return;
                }
            }
            StartWorkerAndPipe();
        });
    }

    private void StopIpcServer()
    {
        NamedPipeServerStream? pipe;
        CancellationTokenSource? cts;
        lock (_gate)
        {
            pipe = _pipeServer;
            cts = _ipcCts;
            _pipeServer = null;
            _ipcCts = null;
        }

        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
        pipe?.Dispose();
    }

    private void KillCurrentWorkerQuietly()
    {
        Process? proc;
        lock (_gate)
        {
            proc = _workerProcess;
            _workerProcess = null;
            _workerPid = 0;
            _isSuspended = false;
        }

        StopIpcServer();

        if (proc is not null)
        {
            try
            {
                proc.Exited -= OnWorkerExited;
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(1000);
                }
            }
            catch
            {
                // Ignore if already exited.
            }
            finally
            {
                proc.Dispose();
            }
        }
    }

    private void SetStatus(WorkerStatus status)
    {
        lock (_gate)
        {
            SetStatusLocked(status);
        }
    }

    private void SetStatusLocked(WorkerStatus status)
    {
        if (_status == status) return;
        _status = status;
        _dispatchToUi(() => StatusChanged?.Invoke(this, status));
    }

    private static unsafe nint CreateKillOnCloseJob()
    {
        nint job = SharedNativeMethods.CreateJobObjectW(0, null);
        if (job == 0) return 0;

        var info = new SharedNativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = new SharedNativeMethods.JOBOBJECT_BASIC_LIMIT_INFORMATION
            {
                LimitFlags = SharedNativeMethods.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE,
            }
        };

        SharedNativeMethods.SetInformationJobObject(
            job,
            SharedNativeMethods.JobObjectExtendedLimitInformation,
            &info,
            (uint)sizeof(SharedNativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION));

        return job;
    }

    public void Dispose()
    {
        bool suspended;
        Process? proc;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _shuttingDown = true;
            suspended = _isSuspended;
            proc = _workerProcess;
        }

        if (proc is not null && !suspended)
        {
            try
            {
                SendHostCommandAsync(new HostToWorkerMessage(HostCommandType.Shutdown)).Wait(400);
                proc.WaitForExit(500);
            }
            catch
            {
                // Fall back to terminate.
            }
        }

        KillCurrentWorkerQuietly();

        if (_jobHandle != 0)
        {
            SharedNativeMethods.CloseHandle(_jobHandle);
        }

        _writeLock.Dispose();
    }
}
