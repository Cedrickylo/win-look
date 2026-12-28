using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace WinLook;

internal static class Program
{
    private const string SingleInstanceMutexName = @"Local\WinLook_SingleInstance_Mutex_v1";

    [STAThread]
    private static void Main(string[] args)
    {
        using var instanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            // Another instance of WinLook is already running in the system tray.
            return;
        }

        WinRT.ComWrappersSupport.InitializeComWrappers();

        Application.Start(p =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            _ = new App();
        });
    }
}
