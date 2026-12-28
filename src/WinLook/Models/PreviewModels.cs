using Microsoft.UI.Xaml.Media;

namespace WinLook.Models;

public enum PreviewKind
{
    Image,
    Svg,
    Video,
    Audio,
    Pdf,
    Text,
    Office,
    Archive,
    Font,
    Folder,
    Summary,
}

public sealed record FileDetailsInfo(
    string FilePath,
    string FileName,
    string FileType,
    long SizeBytes,
    string FormattedSize,
    DateTimeOffset CreatedAt,
    DateTimeOffset ModifiedAt,
    DateTimeOffset AccessedAt,
    FileAttributes Attributes,
    bool IsDirectory,
    string? ExtraMetric = null);

public sealed record ArchiveEntryInfo(
    string Name,
    string RelativePath,
    bool IsDirectory,
    long UncompressedSize,
    long CompressedSize,
    DateTimeOffset? ModifiedAt)
{
    public string IconGlyph => IsDirectory ? "\uE8B7" : "\uE8A5";
    public string SizeText => IsDirectory ? string.Empty : FormatByteSize(UncompressedSize);
    public string CompressedText => IsDirectory || CompressedSize <= 0 ? string.Empty : FormatByteSize(CompressedSize);
    public string ModifiedText => ModifiedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? string.Empty;

    public static string FormatByteSize(long bytes)
    {
        if (bytes < 0) return string.Empty;
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        int idx = 0;
        while (value >= 1024 && idx < units.Length - 1)
        {
            value /= 1024;
            idx++;
        }
        return idx == 0 ? $"{bytes:N0} B" : $"{value:0.##} {units[idx]}";
    }
}

public sealed record ArchivePreviewData(
    string FormatLabel,
    int TotalEntryCount,
    long TotalUncompressedBytes,
    bool IsTruncated,
    IReadOnlyList<ArchiveEntryInfo> Entries);

public sealed record TextPreviewData(
    string Content,
    string EncodingName,
    int LineCount,
    long LoadedBytes,
    long TotalBytes,
    bool IsTruncated);

public sealed record AudioMetadataInfo(
    string Title,
    string Artist,
    string Album,
    uint Year,
    TimeSpan Duration,
    uint BitrateKbps,
    ImageSource? AlbumArt);

public enum WordBlockKind
{
    Heading1,
    Heading2,
    Heading3,
    Paragraph,
    TableRow,
    Image,
}

public sealed record WordBlockInfo(
    WordBlockKind Kind,
    string Text,
    string? MediaEntryPath = null,
    IReadOnlyList<string>? TableCells = null);

public sealed record WordPageInfo(
    int PageNumber,
    IReadOnlyList<WordBlockInfo> Blocks);

public sealed record PptSlideInfo(
    int SlideNumber,
    string Title,
    IReadOnlyList<string> BodyLines,
    IReadOnlyList<string> MediaEntryPaths,
    string? BackgroundHex);

public sealed record SpreadsheetSheetData(
    string Name,
    int ColumnCount,
    int TotalRowsParsed,
    bool IsTruncated,
    int[] ColumnWidths,
    IReadOnlyList<string[]> Rows);

public sealed record OfficeDocumentData(
    string DocumentKind,
    string? Title,
    string? Author,
    string? LastModifiedBy,
    string? UnitCountLabel,
    string PreviewText,
    bool IsTruncated,
    bool CanUseShellPreviewHandler,
    IReadOnlyList<PptSlideInfo>? Slides = null,
    IReadOnlyList<string>? EmbeddedImagePaths = null,
    IReadOnlyList<SpreadsheetSheetData>? Sheets = null,
    IReadOnlyList<WordPageInfo>? WordPages = null);

public sealed record FontPreviewData(
    string FamilyName,
    string SubfamilyName,
    string FormatLabel,
    string? Version,
    string? Designer,
    string? Copyright,
    string? RenderFontFamilyUri,
    int TableCount);

public sealed record ImageDecodeResult(
    int NaturalWidth,
    int NaturalHeight,
    int DecodedWidth,
    int DecodedHeight,
    byte[]? BgraPixels,
    bool UseAnimatedBitmapImage,
    string DecoderName);
