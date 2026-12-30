using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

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
}

public enum WorkerEventType
{
    Ready = 1,
    Suspended = 2,
    Resumed = 3,
    AlwaysOnTopChanged = 4,
}

public sealed record QuickLookSettings(
    bool AlwaysOnTop,
    bool CloseOnFocusLost,
    bool AutoPlayMedia,
    bool AutoResizeToContent);

public sealed record HostToWorkerMessage(
    HostCommandType Type,
    QuickLookSettings? Settings = null,
    bool? BoolValue = null);

public sealed record WorkerToHostMessage(
    WorkerEventType Type,
    bool? BoolValue = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(HostToWorkerMessage))]
[JsonSerializable(typeof(WorkerToHostMessage))]
[JsonSerializable(typeof(QuickLookSettings))]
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
        await pipe.WriteAsync(buffer, ct).ConfigureAwait(false);
        await pipe.FlushAsync(ct).ConfigureAwait(false);
    }
}
