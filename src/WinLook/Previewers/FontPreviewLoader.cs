using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using WinLook.Models;

namespace WinLook.Previewers;

/// <summary>
/// Parses font metadata directly from OpenType/TrueType sfnt, WOFF 1.0, and WOFF 2.0 headers
/// without external libraries, and supplies a DirectWrite FontFamily URI for live specimen preview.
/// </summary>
public static class FontPreviewLoader
{
    public static Task<FontPreviewData> LoadAsync(string filePath, CancellationToken ct)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            string ext = Path.GetExtension(filePath).ToLowerInvariant();
            string fallbackName = Path.GetFileNameWithoutExtension(filePath);

            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            byte[] header = new byte[Math.Min(48, fs.Length)];
            int read = fs.Read(header, 0, header.Length);
            if (read < 12)
            {
                return new FontPreviewData(fallbackName, "Regular", ext.TrimStart('.').ToUpperInvariant(), null, null, null, null, 0);
            }

            uint tag = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0, 4));

            // WOFF 1.0 ("wOFF")
            if (tag == 0x774F4646)
            {
                return ParseWoff1(fs, header, fallbackName);
            }

            // WOFF 2.0 ("wOF2")
            if (tag == 0x774F4632)
            {
                return ParseWoff2(header, fallbackName);
            }

            // TrueType (0x00010000 / "true") or OpenType CFF ("OTTO")
            return ParseSfnt(fs, filePath, tag, fallbackName);
        }, ct);
    }

    private static FontPreviewData ParseSfnt(FileStream fs, string filePath, uint sfntVersion, string fallbackName)
    {
        string format = sfntVersion == 0x4F54544F ? "OpenType (CFF)" : "TrueType (TTF)";
        fs.Position = 4;
        Span<byte> buf = stackalloc byte[16];
        if (fs.Read(buf[..8]) < 8)
        {
            return new FontPreviewData(fallbackName, "Regular", format, null, null, null, BuildFontFamilyUri(filePath, fallbackName), 0);
        }

        ushort numTables = BinaryPrimitives.ReadUInt16BigEndian(buf[..2]);
        uint nameOffset = 0;
        uint nameLength = 0;

        for (int i = 0; i < numTables; i++)
        {
            if (fs.Read(buf) < 16) break;
            uint tableTag = BinaryPrimitives.ReadUInt32BigEndian(buf[..4]);
            if (tableTag == 0x6E616D65) // 'name'
            {
                nameOffset = BinaryPrimitives.ReadUInt32BigEndian(buf[8..12]);
                nameLength = BinaryPrimitives.ReadUInt32BigEndian(buf[12..16]);
                break;
            }
        }

        var meta = nameOffset > 0 && nameLength > 6 && nameLength < 4 * 1024 * 1024
            ? ReadNameTable(fs, nameOffset, (int)nameLength)
            : new Dictionary<ushort, string>();

        string family = GetMeta(meta, 16) ?? GetMeta(meta, 1) ?? fallbackName;
        string subfamily = GetMeta(meta, 17) ?? GetMeta(meta, 2) ?? "Regular";
        string? version = GetMeta(meta, 5);
        string? designer = GetMeta(meta, 9) ?? GetMeta(meta, 8);
        string? copyright = GetMeta(meta, 0);

        return new FontPreviewData(
            FamilyName: family,
            SubfamilyName: subfamily,
            FormatLabel: format,
            Version: version,
            Designer: designer,
            Copyright: copyright,
            RenderFontFamilyUri: BuildFontFamilyUri(filePath, family),
            TableCount: numTables);
    }

    private static FontPreviewData ParseWoff1(FileStream fs, byte[] header, string fallbackName)
    {
        if (header.Length < 44)
        {
            return new FontPreviewData(fallbackName, "Regular", "WOFF 1.0 Web Font", null, null, null, null, 0);
        }

        ushort numTables = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(12, 2));
        ushort majorVer = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(20, 2));
        ushort minorVer = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(22, 2));

        // Locate compressed 'name' table in WOFF directory (20 bytes per table starting at offset 44).
        fs.Position = 44;
        Span<byte> entry = stackalloc byte[20];
        uint offset = 0, compLen = 0, origLen = 0;

        for (int i = 0; i < numTables; i++)
        {
            if (fs.Read(entry) < 20) break;
            uint tag = BinaryPrimitives.ReadUInt32BigEndian(entry[..4]);
            if (tag == 0x6E616D65) // 'name'
            {
                offset = BinaryPrimitives.ReadUInt32BigEndian(entry[4..8]);
                compLen = BinaryPrimitives.ReadUInt32BigEndian(entry[8..12]);
                origLen = BinaryPrimitives.ReadUInt32BigEndian(entry[12..16]);
                break;
            }
        }

        var meta = new Dictionary<ushort, string>();
        if (offset > 0 && compLen > 0 && origLen > 6 && origLen < 2 * 1024 * 1024)
        {
            try
            {
                fs.Position = offset;
                byte[] raw = new byte[compLen];
                int read = fs.Read(raw, 0, raw.Length);
                byte[] nameBytes;
                if (compLen < origLen)
                {
                    using var ms = new MemoryStream(raw, 0, read);
                    using var zlib = new ZLibStream(ms, CompressionMode.Decompress);
                    using var outMs = new MemoryStream((int)origLen);
                    zlib.CopyTo(outMs);
                    nameBytes = outMs.ToArray();
                }
                else
                {
                    nameBytes = raw;
                }

                meta = ParseNameTableBytes(nameBytes);
            }
            catch
            {
                // Keep header-only info if compressed table is malformed.
            }
        }

        string family = GetMeta(meta, 16) ?? GetMeta(meta, 1) ?? fallbackName;
        string subfamily = GetMeta(meta, 17) ?? GetMeta(meta, 2) ?? "Regular";
        string version = GetMeta(meta, 5) ?? $"{majorVer}.{minorVer}";

        return new FontPreviewData(
            FamilyName: family,
            SubfamilyName: subfamily,
            FormatLabel: "WOFF 1.0 Web Font",
            Version: version,
            Designer: GetMeta(meta, 9) ?? GetMeta(meta, 8),
            Copyright: GetMeta(meta, 0),
            RenderFontFamilyUri: null,
            TableCount: numTables);
    }

    private static FontPreviewData ParseWoff2(byte[] header, string fallbackName)
    {
        ushort numTables = header.Length >= 14 ? BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(12, 2)) : (ushort)0;
        ushort majorVer = header.Length >= 26 ? BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(24, 2)) : (ushort)0;
        ushort minorVer = header.Length >= 28 ? BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(26, 2)) : (ushort)0;
        uint flavor = header.Length >= 8 ? BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4, 4)) : 0;
        string flavorStr = flavor == 0x4F54544F ? "CFF" : "TrueType";

        return new FontPreviewData(
            FamilyName: fallbackName,
            SubfamilyName: $"{flavorStr} Outlines",
            FormatLabel: "WOFF 2.0 Web Font (Brotli)",
            Version: majorVer > 0 || minorVer > 0 ? $"{majorVer}.{minorVer}" : null,
            Designer: null,
            Copyright: null,
            RenderFontFamilyUri: null,
            TableCount: numTables);
    }

    private static Dictionary<ushort, string> ReadNameTable(FileStream fs, uint offset, int length)
    {
        fs.Position = offset;
        byte[] bytes = new byte[length];
        int read = fs.Read(bytes, 0, length);
        return read < 6 ? [] : ParseNameTableBytes(bytes.AsSpan(0, read));
    }

    private static Dictionary<ushort, string> ParseNameTableBytes(ReadOnlySpan<byte> data)
    {
        var result = new Dictionary<ushort, string>();
        if (data.Length < 6) return result;

        ushort count = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(2, 2));
        ushort stringOffset = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(4, 2));

        for (int i = 0; i < count; i++)
        {
            int recOff = 6 + i * 12;
            if (recOff + 12 > data.Length) break;

            ushort platformId = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(recOff, 2));
            ushort encodingId = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(recOff + 2, 2));
            ushort languageId = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(recOff + 4, 2));
            ushort nameId = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(recOff + 6, 2));
            ushort strLen = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(recOff + 8, 2));
            ushort strOff = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(recOff + 10, 2));

            int absStart = stringOffset + strOff;
            if (absStart + strLen > data.Length || strLen == 0) continue;

            // Prefer Windows Unicode (Platform 3, Eng-US 0x0409) or Unicode (Platform 0), fallback to Mac Roman (Platform 1).
            bool isPreferred = platformId == 3 && (encodingId == 1 || encodingId == 10) && languageId == 0x0409;
            if (result.ContainsKey(nameId) && !isPreferred) continue;

            string? decoded = null;
            if (platformId is 0 or 3)
            {
                decoded = Encoding.BigEndianUnicode.GetString(data.Slice(absStart, strLen));
            }
            else if (platformId == 1 && encodingId == 0)
            {
                decoded = Encoding.Latin1.GetString(data.Slice(absStart, strLen));
            }

            if (!string.IsNullOrWhiteSpace(decoded))
            {
                result[nameId] = decoded.Trim();
            }
        }

        return result;
    }

    private static string? GetMeta(Dictionary<ushort, string> dict, ushort key) =>
        dict.TryGetValue(key, out string? v) && !string.IsNullOrWhiteSpace(v) ? v : null;

    private static string BuildFontFamilyUri(string filePath, string familyName)
    {
        // WinUI 3 FontFamily accepts absolute file paths with "#FamilyName".
        return $"{filePath}#{familyName}";
    }
}
