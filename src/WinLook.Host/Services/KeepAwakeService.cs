using WinLook.Interop;
using WinLook.Models;

namespace WinLook.Host.Services;

/// <summary>
/// Manages Windows sleep/display prevention using Win32 SetThreadExecutionState.
/// Lives permanently inside the pure Win32 host so Quick Look crashes never interrupt Keep Awake.
/// Uses zero polling timers; a single one-shot Timer is created only for finite presets.
/// </summary>
public sealed class KeepAwakeService : IDisposable
{
    private readonly Action<Action> _dispatchToUi;
    private readonly int _uiThreadId;
    private Timer? _expirationTimer;
    private KeepAwakeMode _mode = KeepAwakeMode.Off;
    private KeepAwakeMode _lastActiveMode = KeepAwakeMode.KeepDisplayAwake;
    private KeepAwakePreset _preset = KeepAwakePreset.Indefinite;
    private DateTimeOffset? _expiresAtUtc;
    private bool _disposed;

    public event EventHandler<KeepAwakeState>? StateChanged;

    public KeepAwakeState CurrentState => new(_mode, _preset, _expiresAtUtc);

    public KeepAwakeService(Action<Action> dispatchToUi)
    {
        _dispatchToUi = dispatchToUi;
        _uiThreadId = Environment.CurrentManagedThreadId;
    }

    public void SetMode(KeepAwakeMode mode)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_mode == mode && (mode == KeepAwakeMode.Off || _preset == KeepAwakePreset.Indefinite))
        {
            return;
        }

        _mode = mode;
        if (mode != KeepAwakeMode.Off)
        {
            _lastActiveMode = mode;
        }

        ApplyStateOnUiThread();
    }

    public void SetPreset(KeepAwakePreset preset)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        _preset = preset;
        if (_mode == KeepAwakeMode.Off)
        {
            _mode = _lastActiveMode;
        }

        ApplyStateOnUiThread();
    }

    private void ApplyStateOnUiThread()
    {
        if (Environment.CurrentManagedThreadId != _uiThreadId)
        {
            _dispatchToUi(ApplyStateOnUiThread);
            return;
        }

        CancelExpirationTimer();

        var flags = _mode switch
        {
            KeepAwakeMode.KeepSystemAwake => SharedNativeMethods.ExecutionState.Continuous | SharedNativeMethods.ExecutionState.SystemRequired,
            KeepAwakeMode.KeepDisplayAwake => SharedNativeMethods.ExecutionState.Continuous | SharedNativeMethods.ExecutionState.SystemRequired | SharedNativeMethods.ExecutionState.DisplayRequired,
            _ => SharedNativeMethods.ExecutionState.Continuous,
        };

        SharedNativeMethods.SetThreadExecutionState(flags);

        if (_mode != KeepAwakeMode.Off && _preset != KeepAwakePreset.Indefinite)
        {
            var duration = TimeSpan.FromMinutes((int)_preset);
            _expiresAtUtc = DateTimeOffset.UtcNow + duration;
            _expirationTimer = new Timer(OnPresetExpired, null, duration, Timeout.InfiniteTimeSpan);
        }
        else
        {
            _expiresAtUtc = null;
        }

        StateChanged?.Invoke(this, CurrentState);
    }

    private void OnPresetExpired(object? state)
    {
        if (_disposed) return;

        _dispatchToUi(() =>
        {
            if (_disposed) return;
            _mode = KeepAwakeMode.Off;
            _expiresAtUtc = null;
            CancelExpirationTimer();
            SharedNativeMethods.SetThreadExecutionState(SharedNativeMethods.ExecutionState.Continuous);
            StateChanged?.Invoke(this, CurrentState);
        });
    }

    private void CancelExpirationTimer()
    {
        var timer = Interlocked.Exchange(ref _expirationTimer, null);
        timer?.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelExpirationTimer();

        if (Environment.CurrentManagedThreadId == _uiThreadId)
        {
            SharedNativeMethods.SetThreadExecutionState(SharedNativeMethods.ExecutionState.Continuous);
        }
        else
        {
            _dispatchToUi(() =>
                SharedNativeMethods.SetThreadExecutionState(SharedNativeMethods.ExecutionState.Continuous));
        }
    }
}
