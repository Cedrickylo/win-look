using System.Runtime.InteropServices;
using WinLook.Interop;

namespace WinLook.Services;

/// <summary>
/// Reliable, zero-polling Windows 11 24H2+ Energy Saver & legacy Battery Saver monitor.
/// Registers Win32 PowerSettingRegisterNotification (DEVICE_NOTIFY_CALLBACK) for both:
/// - GUID_ENERGY_SAVER_STATUS (Win11 24H2+ 3-state: 0=Off, 1=Standard, 2=HighSavings)
/// - GUID_POWER_SAVING_STATUS (Win10 / Win11 &lt;=23H2 legacy Battery Saver: 0=Off, 1=On)
/// </summary>
public sealed unsafe class EnergySaverMonitor : IDisposable
{
    /// <summary>Windows 11 24H2+ 3-state Energy Saver status GUID.</summary>
    public static readonly Guid GuidEnergySaverStatus = new("550E8400-E29B-41D4-A716-446655440000");

    /// <summary>Legacy Windows 10 / 11 &lt;=23H2 Battery Saver status GUID.</summary>
    public static readonly Guid GuidPowerSavingStatus = new("E00958C0-C213-4ACE-AC77-FECCED2EEEA5");

    // Keep static delegate references pinned for the lifetime of the process so the GC
    // can never collect native callback thunks while PowerSettingRegisterNotification is active.
    private static readonly SharedNativeMethods.DeviceNotifyCallbackRoutine s_callbackDelegate = OnPowerSettingCallback;
    private static readonly nint s_callbackPtr = Marshal.GetFunctionPointerForDelegate(s_callbackDelegate);

    private readonly object _gate = new();
    private readonly Action<Action> _dispatchToUi;
    private readonly ManualResetEventSlim _initialEnergySaverEvent = new(false);

    private GCHandle _selfHandle;
    private nint _energySaverRegHandle;
    private nint _legacyPowerSavingRegHandle;

    private uint _energySaverStatus;
    private uint _legacyPowerSavingStatus;
    private bool _winRtEnergySaverOn;
    private bool _effectiveActive;
    private bool _started;
    private bool _disposed;

    public event EventHandler<bool>? EnergySaverChanged;

    public bool IsEnergySaverActive
    {
        get
        {
            lock (_gate)
            {
                return ComputeEffectiveActiveLocked();
            }
        }
    }

    public EnergySaverMonitor(Action<Action> dispatchToUi)
    {
        _dispatchToUi = dispatchToUi;
    }

    /// <summary>
    /// Registers both power-setting callbacks and waits briefly (up to <paramref name="initialWaitMs"/>)
    /// for the initial GUID_ENERGY_SAVER_STATUS callback so startup immediately reflects the live state.
    /// </summary>
    public void Start(int initialWaitMs = 150)
    {
        lock (_gate)
        {
            if (_started || _disposed) return;
            _started = true;
            _selfHandle = GCHandle.Alloc(this);
        }

        var recipient = new SharedNativeMethods.DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
        {
            Callback = s_callbackPtr,
            Context = GCHandle.ToIntPtr(_selfHandle),
        };

        Guid energyGuid = GuidEnergySaverStatus;
        uint err1 = SharedNativeMethods.PowerSettingRegisterNotification(
            in energyGuid,
            SharedNativeMethods.DEVICE_NOTIFY_CALLBACK,
            in recipient,
            out nint energyHandle);

        Guid legacyGuid = GuidPowerSavingStatus;
        uint err2 = SharedNativeMethods.PowerSettingRegisterNotification(
            in legacyGuid,
            SharedNativeMethods.DEVICE_NOTIFY_CALLBACK,
            in recipient,
            out nint legacyHandle);

        lock (_gate)
        {
            if (_disposed)
            {
                if (err1 == 0 && energyHandle != 0) SharedNativeMethods.PowerSettingUnregisterNotification(energyHandle);
                if (err2 == 0 && legacyHandle != 0) SharedNativeMethods.PowerSettingUnregisterNotification(legacyHandle);
                return;
            }

            if (err1 == 0) _energySaverRegHandle = energyHandle;
            if (err2 == 0) _legacyPowerSavingRegHandle = legacyHandle;
        }

        // Wait briefly for the immediate initial GUID_ENERGY_SAVER_STATUS callback from powrprof.
        if (err1 == 0 && initialWaitMs > 0)
        {
            _initialEnergySaverEvent.Wait(initialWaitMs);
        }

        lock (_gate)
        {
            _effectiveActive = ComputeEffectiveActiveLocked();
        }
    }

    /// <summary>
    /// Allows WinUI / Windows App SDK callers to feed PowerManager.EnergySaverStatus == On
    /// into the combined Energy Saver state.
    /// </summary>
    public void SetWinRtEnergySaverOn(bool isOn)
    {
        bool? changedTo = null;
        lock (_gate)
        {
            if (_disposed || _winRtEnergySaverOn == isOn) return;
            _winRtEnergySaverOn = isOn;
            changedTo = UpdateEffectiveStateLocked();
        }

        if (changedTo is bool active)
        {
            DispatchChanged(active);
        }
    }

    private static uint OnPowerSettingCallback(nint context, uint type, nint setting)
    {
        if (type != SharedNativeMethods.PBT_POWERSETTINGCHANGE || context == 0 || setting == 0)
        {
            return 0;
        }

        try
        {
            var handle = GCHandle.FromIntPtr(context);
            if (handle.Target is EnergySaverMonitor monitor)
            {
                monitor.HandlePowerSettingChange(setting);
            }
        }
        catch
        {
            // Never allow managed exceptions to cross back into powrprof.dll native thread.
        }

        return 0;
    }

    private void HandlePowerSettingChange(nint settingPtr)
    {
        var pSetting = (SharedNativeMethods.POWERBROADCAST_SETTING*)settingPtr;
        uint value = pSetting->DataLength >= sizeof(uint)
            ? *(uint*)&pSetting->Data
            : (pSetting->DataLength >= 1 ? pSetting->Data : 0u);

        bool? changedTo = null;
        bool isEnergyGuid = pSetting->PowerSetting == GuidEnergySaverStatus;
        bool isLegacyGuid = pSetting->PowerSetting == GuidPowerSavingStatus;

        if (!isEnergyGuid && !isLegacyGuid)
        {
            return;
        }

        lock (_gate)
        {
            if (_disposed) return;

            if (isEnergyGuid)
            {
                _energySaverStatus = value;
                _initialEnergySaverEvent.Set();
            }
            else if (isLegacyGuid)
            {
                _legacyPowerSavingStatus = value;
            }

            changedTo = UpdateEffectiveStateLocked();
        }

        if (changedTo is bool active)
        {
            DispatchChanged(active);
        }
    }

    private bool ComputeEffectiveActiveLocked()
    {
        if (_energySaverStatus != 0 || _legacyPowerSavingStatus != 0 || _winRtEnergySaverOn)
        {
            return true;
        }

        return SharedNativeMethods.GetSystemPowerStatus(out var status) && status.SystemStatusFlag != 0;
    }

    private bool? UpdateEffectiveStateLocked()
    {
        bool nowActive = ComputeEffectiveActiveLocked();
        if (nowActive == _effectiveActive)
        {
            return null;
        }

        _effectiveActive = nowActive;
        return nowActive;
    }

    private void DispatchChanged(bool isActive)
    {
        if (_disposed) return;
        _dispatchToUi(() =>
        {
            if (!_disposed)
            {
                EnergySaverChanged?.Invoke(this, isActive);
            }
        });
    }

    public void Dispose()
    {
        nint h1, h2;
        GCHandle selfHandle;

        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            h1 = _energySaverRegHandle;
            h2 = _legacyPowerSavingRegHandle;
            _energySaverRegHandle = 0;
            _legacyPowerSavingRegHandle = 0;
            selfHandle = _selfHandle;
            _selfHandle = default;
        }

        // Unregister before freeing the GCHandle so no native callback can fire after free.
        if (h1 != 0) SharedNativeMethods.PowerSettingUnregisterNotification(h1);
        if (h2 != 0) SharedNativeMethods.PowerSettingUnregisterNotification(h2);

        if (selfHandle.IsAllocated)
        {
            selfHandle.Free();
        }

        _initialEnergySaverEvent.Dispose();
    }
}
