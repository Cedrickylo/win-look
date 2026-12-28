using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace WinLook;

internal static class Program
{
    private const string WorkerMutexName = @"Local\WinLook_PreviewWorker_Mutex_v1";

    [STAThread]
    private static void Main(string[] args)
    {
        using var instanceMutex = new Mutex(initiallyOwned: true, WorkerMutexName, out bool createdNew);
        if (!createdNew)
        {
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
