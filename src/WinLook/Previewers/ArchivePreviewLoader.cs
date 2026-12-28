using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Readers;
using WinLook.Models;

namespace WinLook.Previewers;

/// <summary>
/// Header-only archive listing loader (zero extraction to disk or RAM):
/// - .zip via System.IO.Compression.ZipArchive
/// - .7z, .rar, .tar, .gz, .bz2, .xz via SharpCompress (instantiated on demand, disposed immediately)
/// - .iso via lightweight built-in ISO 9660 / Joliet directory header reader
/// </summary>
public static class ArchivePreviewLoader
{
    private const int MaxEntriesDisplayed = 4000;

    public static Task<ArchivePreviewData> LoadAsync(string filePath, CancellationToken ct)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            string ext = Path.GetExtension(filePath).ToLowerInvariant();

            return ext switch
            {
                ".zip" => LoadZip(filePath, ct),
                ".iso" => LoadIso(filePath, ct),
                _ => LoadWithSharpCompress(filePath, ext, ct),
            };
        }, ct);
    }

    private static ArchivePreviewData LoadZip(string filePath, CancellationToken ct)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);

        var entries = new List<ArchiveEntryInfo>(Math.Min(zip.Entries.Count, MaxEntriesDisplayed));
        long totalBytes = 0;
        int totalCount = zip.Entries.Count;

        foreach (var e in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            totalBytes += e.Length;

            if (entries.Count < MaxEntriesDisplayed)
            {
                bool isDir = e.FullName.EndsWith('/') || e.FullName.EndsWith('\\');
                string cleanPath = e.FullName.TrimEnd('/', '\\');
                string name = string.IsNullOrEmpty(e.Name) ? Path.GetFileName(cleanPath) : e.Name;
                entries.Add(new ArchiveEntryInfo(
                    Name: string.IsNullOrEmpty(name) ? cleanPath : name,
                    RelativePath: cleanPath,
                    IsDirectory: isDir,
                    UncompressedSize: e.Length,
                    CompressedSize: e.CompressedLength,
                    ModifiedAt: e.LastWriteTime));
            }
        }

        SortEntries(entries);
        return new ArchivePreviewData("ZIP Archive", totalCount, totalBytes, totalCount > MaxEntriesDisplayed, entries);
    }

    private static ArchivePreviewData LoadWithSharpCompress(string filePath, string ext, CancellationToken ct)
    {
        var entries = new List<ArchiveEntryInfo>();
        long totalBytes = 0;
        int totalCount = 0;
        string formatLabel = $"{ext.TrimStart('.').ToUpperInvariant()} Archive";

        var readerOptions = new ReaderOptions { LeaveStreamOpen = false };

        // Try random-access header-only IArchive first (instant for 7z, rar, tar, zip, gzip).
        try
        {
            using var archive = ArchiveFactory.Open(filePath, readerOptions);
            formatLabel = $"{archive.Type} Archive";

            foreach (var entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                totalCount++;
                totalBytes += Math.Max(0, entry.Size);

                if (entries.Count < MaxEntriesDisplayed)
                {
                    string key = (entry.Key ?? string.Empty).TrimEnd('/', '\\');
                    string name = Path.GetFileName(key);
                    entries.Add(new ArchiveEntryInfo(
                        Name: string.IsNullOrEmpty(name) ? key : name,
                        RelativePath: key,
                        IsDirectory: entry.IsDirectory,
                        UncompressedSize: entry.Size,
                        CompressedSize: entry.CompressedSize,
                        ModifiedAt: entry.LastModifiedTime));
                }
            }

            SortEntries(entries);
            return new ArchivePreviewData(formatLabel, totalCount, totalBytes, totalCount > MaxEntriesDisplayed, entries);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Fallback to forward-only streaming reader for single-stream compressed formats (.bz2, .xz, .tar.gz, .tar.xz).
            entries.Clear();
            totalBytes = 0;
            totalCount = 0;

            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = ReaderFactory.Open(stream, readerOptions);
            formatLabel = $"{reader.ArchiveType} Archive";

            while (reader.MoveToNextEntry())
            {
                ct.ThrowIfCancellationRequested();
                var entry = reader.Entry;
                totalCount++;
                totalBytes += Math.Max(0, entry.Size);

                if (entries.Count < MaxEntriesDisplayed)
                {
                    string key = (entry.Key ?? string.Empty).TrimEnd('/', '\\');
                    string name = Path.GetFileName(key);
                    entries.Add(new ArchiveEntryInfo(
                        Name: string.IsNullOrEmpty(name) ? key : name,
                        RelativePath: key,
                        IsDirectory: entry.IsDirectory,
                        UncompressedSize: entry.Size,
                        CompressedSize: entry.CompressedSize,
                        ModifiedAt: entry.LastModifiedTime));
                }
                else
                {
                    // Stop streaming early once cap is reached so huge .tar.xz archives stay instant.
                    break;
                }
            }

            SortEntries(entries);
            return new ArchivePreviewData(formatLabel, totalCount, totalBytes, totalCount >= MaxEntriesDisplayed, entries);
        }
    }

    /// <summary>
    /// Zero-dependency ISO 9660 / Joliet volume header & directory record reader.
    /// Reads only 2 KB descriptor/directory sectors without touching file payloads.
    /// </summary>
    private static ArchivePreviewData LoadIso(string filePath, CancellationToken ct)
    {
        const int SectorSize = 2048;
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        byte[] sector = new byte[SectorSize];
        uint rootExtent = 0;
        uint rootSize = 0;
        bool isJoliet = false;
        string volumeLabel = "ISO 9660 Image";

        // Volume Descriptors begin at sector 16 (offset 0x8000).
        for (int sec = 16; sec < 48; sec++)
        {
            ct.ThrowIfCancellationRequested();
            long offset = (long)sec * SectorSize;
            if (offset + SectorSize > fs.Length) break;

            fs.Position = offset;
            if (fs.Read(sector, 0, SectorSize) < SectorSize) break;

            // Standard Identifier "CD001" at bytes 1..5
            if (sector[1] != 'C' || sector[2] != 'D' || sector[3] != '0' || sector[4] != '0' || sector[5] != '1')
            {
                break;
            }

            byte type = sector[0];
            if (type == 255) break; // Volume Descriptor Set Terminator

            if (type == 1 && rootExtent == 0) // Primary Volume Descriptor
            {
                string volId = Encoding.ASCII.GetString(sector, 40, 32).Trim();
                if (!string.IsNullOrWhiteSpace(volId)) volumeLabel = $"ISO Image ({volId})";
                rootExtent = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(156 + 2, 4));
                rootSize = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(156 + 10, 4));
            }
            else if (type == 2) // Supplementary Volume Descriptor (check for Joliet UCS-2 escape sequence)
            {
                // Escape sequences at offset 88..119: %/@, %/C, or %/E indicate Joliet UTF-16BE.
                if (sector[88] == 0x25 && sector[89] == 0x2F && sector[90] is 0x40 or 0x43 or 0x45)
                {
                    string volId = Encoding.BigEndianUnicode.GetString(sector, 40, 32).Trim('\0', ' ');
                    if (!string.IsNullOrWhiteSpace(volId)) volumeLabel = $"ISO Image ({volId})";
                    rootExtent = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(156 + 2, 4));
                    rootSize = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(156 + 10, 4));
                    isJoliet = true;
                    break;
                }
            }
        }

        if (rootExtent == 0 || rootSize == 0)
        {
            return new ArchivePreviewData("ISO / UDF Disk Image", 0, 0, false, []);
        }

        var entries = new List<ArchiveEntryInfo>();
        var queue = new Queue<(uint Extent, uint Size, string Prefix)>();
        var visitedExtents = new HashSet<uint>();
        queue.Enqueue((rootExtent, rootSize, string.Empty));
        visitedExtents.Add(rootExtent);

        long totalBytes = 0;
        int totalCount = 0;
        bool truncated = false;

        while (queue.Count > 0 && !truncated)
        {
            ct.ThrowIfCancellationRequested();
            var (extent, dirSize, prefix) = queue.Dequeue();
            long byteOffset = (long)extent * SectorSize;
            int readLen = (int)Math.Min(dirSize, 256 * 1024); // cap per-directory metadata read
            if (byteOffset < 0 || byteOffset + readLen > fs.Length) continue;

            byte[] dirBuf = new byte[readLen];
            fs.Position = byteOffset;
            int actual = fs.Read(dirBuf, 0, readLen);

            int pos = 0;
            while (pos < actual)
            {
                byte recordLen = dirBuf[pos];
                if (recordLen == 0)
                {
                    // Zero padding to next 2048-byte sector boundary.
                    pos = ((pos / SectorSize) + 1) * SectorSize;
                    continue;
                }

                if (pos + recordLen > actual || recordLen < 34) break;

                uint itemExtent = BinaryPrimitives.ReadUInt32LittleEndian(dirBuf.AsSpan(pos + 2, 4));
                uint itemSize = BinaryPrimitives.ReadUInt32LittleEndian(dirBuf.AsSpan(pos + 10, 4));
                byte flags = dirBuf[pos + 25];
                byte nameLen = dirBuf[pos + 32];

                if (pos + 33 + nameLen <= actual && nameLen > 0)
                {
                    // Skip "." (0x00) and ".." (0x01) special directory entries.
                    bool isDotOrDotDot = nameLen == 1 && (dirBuf[pos + 33] == 0x00 || dirBuf[pos + 33] == 0x01);
                    if (!isDotOrDotDot)
                    {
                        string name = isJoliet
                            ? Encoding.BigEndianUnicode.GetString(dirBuf, pos + 33, nameLen)
                            : Encoding.ASCII.GetString(dirBuf, pos + 33, nameLen);

                        // Strip ISO 9660 version suffix ";1".
                        int semiIdx = name.IndexOf(';');
                        if (semiIdx >= 0) name = name[..semiIdx];
                        name = name.TrimEnd('.');

                        bool isDir = (flags & 0x02) != 0;
                        DateTimeOffset? modTime = ParseIsoDate(dirBuf.AsSpan(pos + 18, 7));
                        string relPath = string.IsNullOrEmpty(prefix) ? name : $"{prefix}/{name}";

                        totalCount++;
                        if (!isDir) totalBytes += itemSize;

                        if (entries.Count < MaxEntriesDisplayed)
                        {
                            entries.Add(new ArchiveEntryInfo(name, relPath, isDir, itemSize, itemSize, modTime));
                        }
                        else
                        {
                            truncated = true;
                            break;
                        }

                        if (isDir && visitedExtents.Add(itemExtent))
                        {
                            queue.Enqueue((itemExtent, itemSize, relPath));
                        }
                    }
                }

                pos += recordLen;
            }
        }

        SortEntries(entries);
        return new ArchivePreviewData(volumeLabel, totalCount, totalBytes, truncated, entries);
    }

    private static DateTimeOffset? ParseIsoDate(ReadOnlySpan<byte> b)
    {
        try
        {
            int year = 1900 + b[0];
            int month = Math.Clamp((int)b[1], 1, 12);
            int day = Math.Clamp((int)b[2], 1, 31);
            int hour = Math.Clamp((int)b[3], 0, 23);
            int min = Math.Clamp((int)b[4], 0, 59);
            int sec = Math.Clamp((int)b[5], 0, 59);
            int tzQuarters = unchecked((sbyte)b[6]);
            var offset = TimeSpan.FromMinutes(Math.Clamp(tzQuarters * 15, -720, 840));
            return new DateTimeOffset(year, month, day, hour, min, sec, offset);
        }
        catch
        {
            return null;
        }
    }

    private static void SortEntries(List<ArchiveEntryInfo> entries)
    {
        entries.Sort((a, b) =>
        {
            int dirCmp = b.IsDirectory.CompareTo(a.IsDirectory);
            return dirCmp != 0
                ? dirCmp
                : StringComparer.OrdinalIgnoreCase.Compare(a.RelativePath, b.RelativePath);
        });
    }
}
