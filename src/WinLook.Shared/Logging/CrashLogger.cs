namespace WinLook.Logging;

public static class CrashLogger
{
    private const long MaxLogSizeBytes = 256 * 1024;
    private static readonly object Gate = new();

    public static void Log(string source, Exception? ex)
    {
        if (ex is null) return;
        LogMessage(source, ex.ToString());
    }

    public static void LogMessage(string source, string message)
    {
        try
        {
            lock (Gate)
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "WinLook");
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, "crash.log");

                if (File.Exists(path) && new FileInfo(path).Length > MaxLogSizeBytes)
                {
                    string prev = Path.Combine(dir, "crash.prev.log");
                    File.Move(path, prev, overwrite: true);
                }

                File.AppendAllText(path, $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}] {source}: {message}\n\n");
            }
        }
        catch
        {
            // Never throw from crash logger.
        }
    }
}
