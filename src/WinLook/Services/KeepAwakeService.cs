using Microsoft.UI.Dispatching;
using WinLook.Interop;
using WinLook.Models;

namespace WinLook.Services;

/// <summary>
/// Manages Windows sleep/display prevention using Win32 SetThreadExecutionState.
/// All calls execute on the UI thread because execution state is thread-affine.
/// Uses zero polling timers; a single one-shot Timer is created only for finite presets.
/// </summary>
public sealed class KeepAwakeService : IDisposable
{
    private readonly DispatcherQueue _dispatcherQueue;
    private Timer? _expirationTimer;
    private KeepAwakeMode _mode = KeepAwakeMode.Off;
    private KeepAwakeMode _lastActiveMode = KeepAwakeMode.KeepDisplayAwake;
    private KeepAwakePreset _preset = KeepAwakePreset.Indefinite;
    private DateTimeOffset? _expiresAtUtc;
    private bool _disposed;

    public event EventHandler<KeepAwakeState>? StateChanged;

    public KeepAwakeState CurrentState => new(_mode, _preset, _expiresAtUtc);

    public KeepAwakeService(DispatcherQueue dispatcherQueue)
    {
        _dispatcherQueue = dispatcherQueue;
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
            // Selecting a duration while Off activates the last used awake mode.
            _mode = _lastActiveMode;
        }

        ApplyStateOnUiThread();
    }

    private void ApplyStateOnUiThread()
    {
        if (!_dispatcherQueue.HasThreadAccess)
        {
            _dispatcherQueue.TryEnqueue(ApplyStateOnUiThread);
            return;
        }

        CancelExpirationTimer();

        var flags = _mode switch
        {
            KeepAwakeMode.KeepSystemAwake => NativeMethods.ExecutionState.Continuous | NativeMethods.ExecutionState.SystemRequired,
            KeepAwakeMode.KeepDisplayAwake => NativeMethods.ExecutionState.Continuous | NativeMethods.ExecutionState.SystemRequired | NativeMethods.ExecutionState.DisplayRequired,
            _ => NativeMethods.ExecutionState.Continuous,
        };

        NativeMethods.SetThreadExecutionState(flags);

        if (_mode != KeepAwakeMode.Off && _preset != KeepAwakePreset.Indefinite)
        {
            var duration = TimeSpan.FromMinutes((int)_preset);
            _expiresAtUtc = DateTimeOffset.UtcNow + duration;
            // Single one-shot timer (period = Infinite): zero polling.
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

        _dispatcherQueue.TryEnqueue(() =>
        {
            if (_disposed) return;
            _mode = KeepAwakeMode.Off;
            _expiresAtUtc = null;
            CancelExpirationTimer();
            NativeMethods.SetThreadExecutionState(NativeMethods.ExecutionState.Continuous);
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

        if (_dispatcherQueue.HasThreadAccess)
        {
            NativeMethods.SetThreadExecutionState(NativeMethods.ExecutionState.Continuous);
        }
        else
        {
            _dispatcherQueue.TryEnqueue(() =>
                NativeMethods.SetThreadExecutionState(NativeMethods.ExecutionState.Continuous));
        }
    }
}
