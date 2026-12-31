using System.Runtime.InteropServices;
using WinLook.Interop;
using WinLook.Logging;
using WinLook.Models;

namespace WinLook.Host.Services;

/// <summary>
/// Manages Windows sleep and display prevention using both modern Win32 Power Requests
/// (PowerCreateRequest / PowerSetRequest with Display, System, and Modern Standby Execution flags)
/// and SetThreadExecutionState on the persistent host UI thread.
/// Lives permanently inside the pure Win32 host so Quick Look crashes never interrupt Keep Awake.
/// Uses zero timers while Off; while active, maintains a lightweight 45s keep-alive heartbeat
/// and recovers cleanly across sleep/resume, AC/DC switches, and session lock/unlock.
/// </summary>
public sealed unsafe class KeepAwakeService : IDisposable
{
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(45);

    [Flags]
    private enum ActivePowerRequests : uint
    {
        None = 0,
        DisplayRequired = 1 << 0,
        SystemRequired = 1 << 1,
        ExecutionRequired = 1 << 2,
    }

    private readonly Action<Action> _dispatchToUi;
    private readonly int _uiThreadId;
    private Timer? _expirationTimer;
    private Timer? _heartbeatTimer;

    private nint _powerRequestHandle;
    private ActivePowerRequests _activePowerRequests;

    private KeepAwakeMode _mode = KeepAwakeMode.Off;
    private KeepAwakeMode _lastActiveMode = KeepAwakeMode.KeepDisplayAwake;
    private KeepAwakePreset _preset = KeepAwakePreset.Indefinite;
    private DateTimeOffset? _expiresAtUtc;
    private string? _lastTooltipSuffix;
    private bool _disposed;

    public event EventHandler<KeepAwakeState>? StateChanged;
    public event EventHandler? TooltipRefreshRequested;

    public KeepAwakeState CurrentState => new(_mode, _preset, _expiresAtUtc);

    public KeepAwakeService(Action<Action> dispatchToUi)
    {
        _dispatchToUi = dispatchToUi;
        _uiThreadId = Environment.CurrentManagedThreadId;
    }

    public void SetMode(KeepAwakeMode mode)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (Environment.CurrentManagedThreadId != _uiThreadId)
        {
            _dispatchToUi(() =>
            {
                if (!_disposed) SetMode(mode);
            });
            return;
        }

        if (_mode == KeepAwakeMode.Off && mode == KeepAwakeMode.Off)
        {
            return;
        }

        _mode = mode;
        if (mode != KeepAwakeMode.Off)
        {
            _lastActiveMode = mode;
        }

        ApplyStateOnUiThread(resetExpirationClock: true);
    }

    public void SetPreset(KeepAwakePreset preset)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (Environment.CurrentManagedThreadId != _uiThreadId)
        {
            _dispatchToUi(() =>
            {
                if (!_disposed) SetPreset(preset);
            });
            return;
        }

        _preset = preset;
        if (_mode == KeepAwakeMode.Off)
        {
            _mode = _lastActiveMode;
        }

        ApplyStateOnUiThread(resetExpirationClock: true);
    }

    /// <summary>
    /// Re-creates active kernel power requests and re-asserts thread execution state after
    /// OS resume, AC/DC power transitions, or session unlock.
    /// </summary>
    public void ReassertActiveState()
    {
        if (_disposed) return;

        if (Environment.CurrentManagedThreadId != _uiThreadId)
        {
            _dispatchToUi(ReassertActiveState);
            return;
        }

        if (_mode == KeepAwakeMode.Off)
        {
            return;
        }

        if (_expiresAtUtc is { } exp && DateTimeOffset.UtcNow >= exp)
        {
            ExpireOnUiThread();
            return;
        }

        ApplyStateOnUiThread(resetExpirationClock: false);
    }

    private void ApplyStateOnUiThread(bool resetExpirationClock)
    {
        CancelTimers();

        if (_mode == KeepAwakeMode.Off)
        {
            _expiresAtUtc = null;
            _lastTooltipSuffix = null;
            ClearPowerRequest();
            ApplyThreadExecutionState(KeepAwakeMode.Off, pulseIdleReset: false);
            StateChanged?.Invoke(this, CurrentState);
            return;
        }

        if (_preset != KeepAwakePreset.Indefinite)
        {
            TimeSpan remaining;
            if (resetExpirationClock || _expiresAtUtc is null)
            {
                remaining = TimeSpan.FromMinutes((int)_preset);
                _expiresAtUtc = DateTimeOffset.UtcNow + remaining;
            }
            else
            {
                remaining = _expiresAtUtc.Value - DateTimeOffset.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    ExpireOnUiThread();
                    return;
                }
            }

            _expirationTimer = new Timer(OnPresetExpired, null, remaining, Timeout.InfiniteTimeSpan);
        }
        else
        {
            _expiresAtUtc = null;
        }

        ApplyPowerRequest(_mode);
        ApplyThreadExecutionState(_mode, pulseIdleReset: true);

        _heartbeatTimer = new Timer(OnHeartbeatTick, null, HeartbeatInterval, HeartbeatInterval);
        _lastTooltipSuffix = CurrentState.ToTooltipSuffix();

        StateChanged?.Invoke(this, CurrentState);
    }

    private void OnHeartbeatTick(object? state)
    {
        if (_disposed) return;

        _dispatchToUi(() =>
        {
            if (_disposed || _mode == KeepAwakeMode.Off) return;

            if (_expiresAtUtc is { } exp && DateTimeOffset.UtcNow >= exp)
            {
                ExpireOnUiThread();
                return;
            }

            if (_powerRequestHandle == 0)
            {
                ApplyPowerRequest(_mode);
            }

            ApplyThreadExecutionState(_mode, pulseIdleReset: true);

            if (_expiresAtUtc is not null)
            {
                string tooltipSuffix = CurrentState.ToTooltipSuffix();
                if (!string.Equals(tooltipSuffix, _lastTooltipSuffix, StringComparison.Ordinal))
                {
                    _lastTooltipSuffix = tooltipSuffix;
                    TooltipRefreshRequested?.Invoke(this, EventArgs.Empty);
                }
            }
        });
    }

    private void OnPresetExpired(object? state)
    {
        if (_disposed) return;

        _dispatchToUi(() =>
        {
            if (_disposed) return;
            ExpireOnUiThread();
        });
    }

    private void ExpireOnUiThread()
    {
        if (_mode == KeepAwakeMode.Off) return;

        _mode = KeepAwakeMode.Off;
        _expiresAtUtc = null;
        _lastTooltipSuffix = null;
        CancelTimers();
        ClearPowerRequest();
        ApplyThreadExecutionState(KeepAwakeMode.Off, pulseIdleReset: false);
        StateChanged?.Invoke(this, CurrentState);
    }

    private void ApplyPowerRequest(KeepAwakeMode mode)
    {
        ClearPowerRequest();

        if (mode == KeepAwakeMode.Off)
        {
            return;
        }

        string reason = mode == KeepAwakeMode.KeepDisplayAwake
            ? "WinLook Keep Display Awake"
            : "WinLook Keep System Awake";

        nint handle;
        fixed (char* reasonPtr = reason)
        {
            var context = new SharedNativeMethods.REASON_CONTEXT
            {
                Version = SharedNativeMethods.POWER_REQUEST_CONTEXT_VERSION,
                Flags = SharedNativeMethods.POWER_REQUEST_CONTEXT_SIMPLE_STRING,
                Reason = new SharedNativeMethods.REASON_CONTEXT_REASON
                {
                    SimpleReasonString = (nint)reasonPtr,
                },
            };

            handle = SharedNativeMethods.PowerCreateRequest(in context);
        }

        if (handle == 0 || handle == new nint(-1))
        {
            int err = Marshal.GetLastWin32Error();
            CrashLogger.LogMessage("KeepAwakeService", $"PowerCreateRequest failed with Win32 error {err}.");
            return;
        }

        _powerRequestHandle = handle;

        if (SharedNativeMethods.PowerSetRequest(handle, SharedNativeMethods.PowerRequestType.SystemRequired))
        {
            _activePowerRequests |= ActivePowerRequests.SystemRequired;
        }
        else
        {
            CrashLogger.LogMessage("KeepAwakeService", $"PowerSetRequest(SystemRequired) failed with Win32 error {Marshal.GetLastWin32Error()}.");
        }

        // ExecutionRequired prevents Windows 11 Modern Standby (S0) / DAM from suspending execution.
        if (SharedNativeMethods.PowerSetRequest(handle, SharedNativeMethods.PowerRequestType.ExecutionRequired))
        {
            _activePowerRequests |= ActivePowerRequests.ExecutionRequired;
        }
        else
        {
            CrashLogger.LogMessage("KeepAwakeService", $"PowerSetRequest(ExecutionRequired) failed with Win32 error {Marshal.GetLastWin32Error()}.");
        }

        if (mode == KeepAwakeMode.KeepDisplayAwake)
        {
            if (SharedNativeMethods.PowerSetRequest(handle, SharedNativeMethods.PowerRequestType.DisplayRequired))
            {
                _activePowerRequests |= ActivePowerRequests.DisplayRequired;
            }
            else
            {
                CrashLogger.LogMessage("KeepAwakeService", $"PowerSetRequest(DisplayRequired) failed with Win32 error {Marshal.GetLastWin32Error()}.");
            }
        }
    }

    private void ClearPowerRequest()
    {
        nint handle = _powerRequestHandle;
        ActivePowerRequests active = _activePowerRequests;
        _powerRequestHandle = 0;
        _activePowerRequests = ActivePowerRequests.None;

        if (handle == 0 || handle == new nint(-1))
        {
            return;
        }

        if ((active & ActivePowerRequests.DisplayRequired) != 0)
        {
            SharedNativeMethods.PowerClearRequest(handle, SharedNativeMethods.PowerRequestType.DisplayRequired);
        }

        if ((active & ActivePowerRequests.ExecutionRequired) != 0)
        {
            SharedNativeMethods.PowerClearRequest(handle, SharedNativeMethods.PowerRequestType.ExecutionRequired);
        }

        if ((active & ActivePowerRequests.SystemRequired) != 0)
        {
            SharedNativeMethods.PowerClearRequest(handle, SharedNativeMethods.PowerRequestType.SystemRequired);
        }

        SharedNativeMethods.CloseHandle(handle);
    }

    private static void ApplyThreadExecutionState(KeepAwakeMode mode, bool pulseIdleReset)
    {
        var continuousFlags = mode switch
        {
            KeepAwakeMode.KeepSystemAwake => SharedNativeMethods.ExecutionState.Continuous
                | SharedNativeMethods.ExecutionState.SystemRequired,
            KeepAwakeMode.KeepDisplayAwake => SharedNativeMethods.ExecutionState.Continuous
                | SharedNativeMethods.ExecutionState.SystemRequired
                | SharedNativeMethods.ExecutionState.DisplayRequired,
            _ => SharedNativeMethods.ExecutionState.Continuous,
        };

        var prev = SharedNativeMethods.SetThreadExecutionState(continuousFlags);
        if (prev == SharedNativeMethods.ExecutionState.None)
        {
            CrashLogger.LogMessage("KeepAwakeService", $"SetThreadExecutionState({continuousFlags}) failed with Win32 error {Marshal.GetLastWin32Error()}.");
        }

        if (pulseIdleReset && mode != KeepAwakeMode.Off)
        {
            // A non-continuous call preserves ES_CONTINUOUS flags while explicitly resetting
            // Windows display and system idle countdown timers.
            var pulseFlags = mode == KeepAwakeMode.KeepDisplayAwake
                ? SharedNativeMethods.ExecutionState.SystemRequired | SharedNativeMethods.ExecutionState.DisplayRequired
                : SharedNativeMethods.ExecutionState.SystemRequired;

            SharedNativeMethods.SetThreadExecutionState(pulseFlags);
        }
    }

    private void CancelTimers()
    {
        Interlocked.Exchange(ref _expirationTimer, null)?.Dispose();
        Interlocked.Exchange(ref _heartbeatTimer, null)?.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelTimers();

        if (Environment.CurrentManagedThreadId == _uiThreadId)
        {
            ClearPowerRequest();
            ApplyThreadExecutionState(KeepAwakeMode.Off, pulseIdleReset: false);
        }
        else
        {
            _dispatchToUi(() =>
            {
                ClearPowerRequest();
                ApplyThreadExecutionState(KeepAwakeMode.Off, pulseIdleReset: false);
            });
        }
    }
}
