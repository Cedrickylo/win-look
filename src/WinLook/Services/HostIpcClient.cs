using System.IO.Pipes;
using WinLook.Ipc;
using WinLook.Logging;
using WinLook.Models;

namespace WinLook.Services;

/// <summary>
/// Named-pipe client inside WinLook.Preview.exe that receives lifecycle & settings commands
/// from WinLook.exe (Host). Zero polling; strictly async ReadLineAsync.
/// </summary>
public sealed class HostIpcClient : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private NamedPipeClientStream? _pipe;
    private bool _disposed;

    public event EventHandler<QuickLookSettings>? SettingsReceived;
    public event EventHandler? SuspendRequested;
    public event EventHandler? ResumeRequested;
    public event EventHandler? AppearanceChanged;
    public event EventHandler<bool>? EnergySaverChanged;
    public event EventHandler? ShutdownRequested;
    public event EventHandler<(UpdateWindowPayload Payload, UpdateNotificationMode Mode)>? ShowUpdateToastReceived;
    public event EventHandler<UpdateWindowPayload>? OpenUpdateWindowReceived;
    public event EventHandler<UpdateWindowPayload>? UpdateStateChangedReceived;
    public event EventHandler<AboutWindowPayload>? OpenAboutWindowReceived;

    public void Start()
    {
        _ = RunAsync(_cts.Token);
    }

    public async Task SendAsync(WorkerToHostMessage message)
    {
        var pipe = _pipe;
        if (pipe is null || !pipe.IsConnected || _disposed) return;

        await _writeLock.WaitAsync(_cts.Token).ConfigureAwait(false);
        try
        {
            if (pipe.IsConnected)
            {
                await IpcProtocol.WriteMessageAsync(pipe, message, _cts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // Host disconnected or shutting down.
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            var pipe = new NamedPipeClientStream(
                ".",
                IpcProtocol.PipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

            _pipe = pipe;
            await pipe.ConnectAsync(5000, ct).ConfigureAwait(false);

            await SendAsync(new WorkerToHostMessage(WorkerEventType.Ready)).ConfigureAwait(false);

            using var reader = IpcProtocol.CreateReader(pipe);
            while (!ct.IsCancellationRequested && pipe.IsConnected)
            {
                var msg = await IpcProtocol.ReadHostMessageAsync(reader, ct).ConfigureAwait(false);
                if (msg is null) break;

                switch (msg.Type)
                {
                    case HostCommandType.SetSettings when msg.Settings is not null:
                        SettingsReceived?.Invoke(this, msg.Settings);
                        break;
                    case HostCommandType.Suspend:
                        SuspendRequested?.Invoke(this, EventArgs.Empty);
                        break;
                    case HostCommandType.Resume:
                        ResumeRequested?.Invoke(this, EventArgs.Empty);
                        break;
                    case HostCommandType.AppearanceChanged:
                        AppearanceChanged?.Invoke(this, EventArgs.Empty);
                        break;
                    case HostCommandType.EnergySaverChanged when msg.BoolValue is bool energySaverOn:
                        EnergySaverChanged?.Invoke(this, energySaverOn);
                        break;
                    case HostCommandType.ShowUpdateToast when msg.UpdatePayload is not null:
                        ShowUpdateToastReceived?.Invoke(this, (msg.UpdatePayload, msg.NotificationMode ?? UpdateNotificationMode.Silent));
                        break;
                    case HostCommandType.OpenUpdateWindow when msg.UpdatePayload is not null:
                        OpenUpdateWindowReceived?.Invoke(this, msg.UpdatePayload);
                        break;
                    case HostCommandType.UpdateStateChanged when msg.UpdatePayload is not null:
                        UpdateStateChangedReceived?.Invoke(this, msg.UpdatePayload);
                        break;
                    case HostCommandType.OpenAboutWindow when msg.AboutPayload is not null:
                        OpenAboutWindowReceived?.Invoke(this, msg.AboutPayload);
                        break;
                    case HostCommandType.Shutdown:
                        ShutdownRequested?.Invoke(this, EventArgs.Empty);
                        return;
                }
            }

            // If pipe disconnected unexpectedly while hosted, exit so the Host can cleanly recover.
            if (!ct.IsCancellationRequested)
            {
                ShutdownRequested?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on dispose.
        }
        catch (TimeoutException)
        {
            CrashLogger.LogMessage("HostIpcClient", "Timed out waiting for Host pipe; continuing standalone.");
        }
        catch (IOException)
        {
            if (!ct.IsCancellationRequested)
            {
                ShutdownRequested?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (Exception ex)
        {
            CrashLogger.Log("HostIpcClient", ex);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        _pipe?.Dispose();
        _pipe = null;
        _cts.Dispose();
        _writeLock.Dispose();
    }
}
