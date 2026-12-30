using System.Runtime;
using WinLook.Interop;

namespace WinLook.Services;

/// <summary>
/// Manages Windows 11 EcoQoS (Efficiency Mode), Energy Saver throttling, process priority,
/// and on-demand memory trimming so WinLook consumes minimal CPU, GPU, RAM, and battery.
/// </summary>
public static unsafe class ResourceOptimizer
{
    private static readonly object s_gate = new();
    private static bool s_isEfficiencyMode;
    private static bool s_isEnergySaverMode;
    private static bool s_hasApplied;
    private static uint s_lastStateMask;
    private static uint s_lastPriorityClass;

    public static bool IsEnergySaverMode
    {
        get
        {
            lock (s_gate) return s_isEnergySaverMode;
        }
    }

    /// <summary>
    /// Enables or disables Windows 11 Efficiency Mode (EcoQoS + IGNORE_TIMER_RESOLUTION + BELOW_NORMAL priority).
    /// When Energy Saver is active, EcoQoS + IDLE_PRIORITY_CLASS remains locked on even if <paramref name="enable"/> is false.
    /// </summary>
    public static void SetEfficiencyMode(bool enable)
    {
        lock (s_gate)
        {
            s_isEfficiencyMode = enable;
            ApplyCurrentPowerProfileLocked();
        }
    }

    /// <summary>
    /// Locks process power throttling into EcoQoS (EXECUTION_SPEED | IGNORE_TIMER_RESOLUTION)
    /// and IDLE_PRIORITY_CLASS while Windows Energy Saver is active.
    /// </summary>
    public static void SetEnergySaverMode(bool active)
    {
        lock (s_gate)
        {
            s_isEnergySaverMode = active;
            ApplyCurrentPowerProfileLocked();
        }
    }

    private static void ApplyCurrentPowerProfileLocked()
    {
        const uint ecoMask = SharedNativeMethods.PROCESS_POWER_THROTTLING_EXECUTION_SPEED
                           | SharedNativeMethods.PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION;

        uint desiredStateMask;
        uint desiredPriority;

        if (s_isEnergySaverMode)
        {
            desiredStateMask = ecoMask;
            desiredPriority = SharedNativeMethods.IDLE_PRIORITY_CLASS;
        }
        else if (s_isEfficiencyMode)
        {
            desiredStateMask = ecoMask;
            desiredPriority = SharedNativeMethods.BELOW_NORMAL_PRIORITY_CLASS;
        }
        else
        {
            desiredStateMask = 0u;
            desiredPriority = SharedNativeMethods.NORMAL_PRIORITY_CLASS;
        }

        if (s_hasApplied && s_lastStateMask == desiredStateMask && s_lastPriorityClass == desiredPriority)
        {
            return;
        }

        s_hasApplied = true;
        s_lastStateMask = desiredStateMask;
        s_lastPriorityClass = desiredPriority;

        nint hProcess = SharedNativeMethods.GetCurrentProcess();

        var throttling = new SharedNativeMethods.PROCESS_POWER_THROTTLING_STATE
        {
            Version = SharedNativeMethods.PROCESS_POWER_THROTTLING_CURRENT_VERSION,
            ControlMask = ecoMask,
            StateMask = desiredStateMask,
        };

        SharedNativeMethods.SetProcessInformation(
            hProcess,
            SharedNativeMethods.ProcessPowerThrottling,
            &throttling,
            sizeof(SharedNativeMethods.PROCESS_POWER_THROTTLING_STATE));

        SharedNativeMethods.SetPriorityClass(hProcess, desiredPriority);
    }

    /// <summary>
    /// Compacts the managed heap (including LOH pixel buffers) and asks Windows to trim
    /// freed physical pages from the process working set. Called strictly once on idle transition.
    /// </summary>
    public static void TrimMemoryToIdleBaseline()
    {
        try
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        }
        catch
        {
            // Ignore transient GC exceptions.
        }

        try
        {
            // Passing -1, -1 instructs Windows to trim unused pages from the working set.
            SharedNativeMethods.SetProcessWorkingSetSizeEx(
                SharedNativeMethods.GetCurrentProcess(),
                new nint(-1),
                new nint(-1),
                0);
        }
        catch
        {
            // Ignore if OS declines working set trim.
        }
    }
}
