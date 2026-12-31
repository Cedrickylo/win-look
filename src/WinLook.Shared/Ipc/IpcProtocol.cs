using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using WinLook.Models;

namespace WinLook.Ipc;

public enum WorkerStatus
{
    Starting = 0,
    Running = 1,
    Suspended = 2,
    CrashedPaused = 3,
    Stopped = 4,
}

public enum HostCommandType
{
    SetSettings = 1,
    Suspend = 2,
    Resume = 3,
    AppearanceChanged = 4,
    Shutdown = 5,
    EnergySaverChanged = 6,
    ShowUpdateToast = 7,
    OpenUpdateWindow = 8,
    UpdateStateChanged = 9,
    OpenAboutWindow = 10,
}

public enum WorkerEventType
{
    Ready = 1,
    Suspended = 2,
    Resumed = 3,
    AlwaysOnTopChanged = 4,
    RequestUpdateCheck = 5,
    RequestStartDownload = 6,
    RequestCancelDownload = 7,
    RequestSkipVersion = 8,
    UpdateSettingsChanged = 9,
    UpdateWindowClosed = 10,
    ToastActionInvoked = 11,
    AboutWindowClosed = 12,
    RequestOpenUpdateWindow = 13,
}

public sealed record QuickLookSettings(
    bool AlwaysOnTop,
    bool CloseOnFocusLost,
    bool AutoPlayMedia,
    bool AutoResizeToContent);

public sealed record AboutWindowPayload(
    string AppVersion,
    string Architecture,
    bool IsPortableMode,
    int? AnchorX = null,
    int? AnchorY = null);

public sealed record HostToWorkerMessage(
    HostCommandType Type,
    QuickLookSettings? Settings = null,
    bool? BoolValue = null,
    UpdateWindowPayload? UpdatePayload = null,
    UpdateNotificationMode? NotificationMode = null,
    AboutWindowPayload? AboutPayload = null);

public sealed record WorkerToHostMessage(
    WorkerEventType Type,
    bool? BoolValue = null,
    string? StringValue = null,
    UpdateSettings? UpdateSettings = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(HostToWorkerMessage))]
[JsonSerializable(typeof(WorkerToHostMessage))]
[JsonSerializable(typeof(QuickLookSettings))]
[JsonSerializable(typeof(UpdateSettings))]
[JsonSerializable(typeof(UpdateReleaseInfo))]
[JsonSerializable(typeof(UpdateProgressInfo))]
[JsonSerializable(typeof(UpdateWindowPayload))]
[JsonSerializable(typeof(AboutWindowPayload))]
internal sealed partial class IpcJsonContext : JsonSerializerContext
{
}

public static class IpcProtocol
{
    public const string PipeName = "WinLook_IPC_v1";
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static async Task WriteMessageAsync(PipeStream pipe, HostToWorkerMessage message, CancellationToken ct)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(message, IpcJsonContext.Default.HostToWorkerMessage);
        await WriteLineAsync(pipe, json, ct).ConfigureAwait(false);
    }

    public static async Task WriteMessageAsync(PipeStream pipe, WorkerToHostMessage message, CancellationToken ct)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(message, IpcJsonContext.Default.WorkerToHostMessage);
        await WriteLineAsync(pipe, json, ct).ConfigureAwait(false);
    }

    public static async Task<HostToWorkerMessage?> ReadHostMessageAsync(StreamReader reader, CancellationToken ct)
    {
        string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(line)) return null;
        return JsonSerializer.Deserialize(line, IpcJsonContext.Default.HostToWorkerMessage);
    }

    public static async Task<WorkerToHostMessage?> ReadWorkerMessageAsync(StreamReader reader, CancellationToken ct)
    {
        string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(line)) return null;
        return JsonSerializer.Deserialize(line, IpcJsonContext.Default.WorkerToHostMessage);
    }

    public static StreamReader CreateReader(PipeStream pipe) =>
        new(pipe, Utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);

    private static async Task WriteLineAsync(PipeStream pipe, byte[] utf8Json, CancellationToken ct)
    {
        byte[] buffer = new byte[utf8Json.Length + 1];
        Buffer.BlockCopy(utf8Json, 0, buffer, 0, utf8Json.Length);
        buffer[^1] = (byte)'\n';
        // Do NOT call pipe.FlushAsync() on Windows named pipes: PipeStream.FlushAsync invokes
        // FlushFileBuffers, which blocks until the remote peer drains all written bytes and
        // deadlocks bidirectional handshakes when both ends write before entering their read loop.
        await pipe.WriteAsync(buffer, ct).ConfigureAwait(false);
    }
}
