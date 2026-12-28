using System.Buffers;
using System.Text;
using WinLook.Models;

namespace WinLook.Previewers;

/// <summary>
/// Streams text and source code files capped to the first 256 KB by default using ArrayPool
/// to avoid LOH allocations, with an on-demand full load option when the user clicks "Load rest".
/// </summary>
public static class TextPreviewLoader
{
    public const int InitialCapBytes = 256 * 1024; // 256 KB

    public static Task<TextPreviewData> LoadInitialAsync(string filePath, CancellationToken ct) =>
        LoadCoreAsync(filePath, InitialCapBytes, ct);

    public static Task<TextPreviewData> LoadFullAsync(string filePath, CancellationToken ct) =>
        LoadCoreAsync(filePath, maxBytes: null, ct);

    private static async Task<TextPreviewData> LoadCoreAsync(string filePath, int? maxBytes, CancellationToken ct)
    {
        await using var fs = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 16384,
            useAsync: true);

        long totalBytes = fs.Length;
        int bytesToRead = maxBytes.HasValue
            ? (int)Math.Min(totalBytes, maxBytes.Value)
            : (int)Math.Min(totalBytes, 32 * 1024 * 1024); // Safety cap at 32 MB for UI text layout

        byte[] buffer = ArrayPool<byte>.Shared.Rent(Math.Max(1, bytesToRead));
        try
        {
            int totalRead = 0;
            while (totalRead < bytesToRead)
            {
                int read = await fs.ReadAsync(buffer.AsMemory(totalRead, bytesToRead - totalRead), ct).ConfigureAwait(false);
                if (read == 0) break;
                totalRead += read;
            }

            ct.ThrowIfCancellationRequested();

            var (encoding, preambleLen) = DetectEncoding(buffer.AsSpan(0, totalRead));
            int validLen = totalRead;

            // Avoid cutting a multi-byte UTF-8 sequence mid-character when truncated at 256 KB.
            if (totalRead < totalBytes && encoding.CodePage == Encoding.UTF8.CodePage)
            {
                validLen = TrimTrailingIncompleteUtf8(buffer, totalRead);
            }

            string text = encoding.GetString(buffer, preambleLen, Math.Max(0, validLen - preambleLen));
            // Normalize NUL bytes if any so WinUI TextBox doesn't silently truncate rendering.
            if (text.Contains('\0'))
            {
                text = text.Replace('\0', ' ');
            }

            int lineCount = CountLines(text);
            bool isTruncated = totalRead < totalBytes;

            return new TextPreviewData(
                Content: text,
                EncodingName: encoding.WebName.ToUpperInvariant(),
                LineCount: lineCount,
                LoadedBytes: validLen,
                TotalBytes: totalBytes,
                IsTruncated: isTruncated);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static (Encoding Encoding, int PreambleLength) DetectEncoding(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF)
            return (Encoding.UTF8, 3);
        if (data.Length >= 2 && data[0] == 0xFF && data[1] == 0xFE)
            return (Encoding.Unicode, 2);
        if (data.Length >= 2 && data[0] == 0xFE && data[1] == 0xFF)
            return (Encoding.BigEndianUnicode, 2);
        return (Encoding.UTF8, 0);
    }

    private static int TrimTrailingIncompleteUtf8(byte[] buffer, int length)
    {
        if (length == 0) return 0;
        int i = length - 1;
        int back = 0;
        while (i >= 0 && back < 4 && (buffer[i] & 0xC0) == 0x80)
        {
            i--;
            back++;
        }

        if (i < 0) return length;

        byte lead = buffer[i];
        int expectedLen = lead switch
        {
            < 0x80 => 1,
            >= 0xC0 and < 0xE0 => 2,
            >= 0xE0 and < 0xF0 => 3,
            >= 0xF0 => 4,
            _ => 1,
        };

        int actualLen = length - i;
        return actualLen < expectedLen ? i : length;
    }

    private static int CountLines(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        int lines = 1;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n') lines++;
        }
        return lines;
    }
}
