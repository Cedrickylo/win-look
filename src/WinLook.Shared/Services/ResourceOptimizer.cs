using System.Runtime;
using WinLook.Interop;

namespace WinLook.Services;

/// <summary>
/// Manages Windows 11 EcoQoS (Efficiency Mode), process priority, and on-demand memory trimming
/// so WinLook consumes minimal CPU, GPU, RAM, and battery while idle or running Keep Awake.
/// </summary>
public static unsafe class ResourceOptimizer
{
    private static bool s_isEfficiencyMode;

    /// <summary>
    /// Enables or disables Windows 11 Efficiency Mode (EcoQoS + BELOW_NORMAL priority).
    /// When enabled, Windows schedules the app on E-cores at minimal power/voltage.
    /// Keep Awake (SetThreadExecutionState) remains 100% effective in EcoQoS with 0% CPU overhead.
    /// </summary>
    public static void SetEfficiencyMode(bool enable)
    {
        if (s_isEfficiencyMode == enable) return;
        s_isEfficiencyMode = enable;

        nint hProcess = SharedNativeMethods.GetCurrentProcess();

        var throttling = new SharedNativeMethods.PROCESS_POWER_THROTTLING_STATE
        {
            Version = SharedNativeMethods.PROCESS_POWER_THROTTLING_CURRENT_VERSION,
            ControlMask = SharedNativeMethods.PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
            StateMask = enable ? SharedNativeMethods.PROCESS_POWER_THROTTLING_EXECUTION_SPEED : 0u,
        };

        SharedNativeMethods.SetProcessInformation(
            hProcess,
            SharedNativeMethods.ProcessPowerThrottling,
            &throttling,
            sizeof(SharedNativeMethods.PROCESS_POWER_THROTTLING_STATE));

        SharedNativeMethods.SetPriorityClass(
            hProcess,
            enable ? SharedNativeMethods.BELOW_NORMAL_PRIORITY_CLASS : SharedNativeMethods.NORMAL_PRIORITY_CLASS);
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
