using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using WinLook.Models;

namespace WinLook.Previewers;

/// <summary>
/// Lightweight OpenXML metadata, text, and visual slide/media previewer for .docx, .xlsx, and .pptx
/// using System.IO.Compression + XDocument directly (zero Office COM interop startup lag).
/// </summary>
public static partial class OfficePreviewLoader
{
    private const int MaxPreviewChars = 120_000;

    private static readonly HashSet<string> SupportedEmbeddedImageExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".tif", ".tiff"
    };

    /// <summary>
    /// Fast header-only central-directory count of slides in a .pptx package (no extraction).
    /// </summary>
    public static int TryGetPptxSlideCount(string filePath)
    {
        if (!Path.GetExtension(filePath).Equals(".pptx", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);
            return zip.Entries.Count(e =>
                e.FullName.StartsWith("ppt/slides/slide", StringComparison.OrdinalIgnoreCase)
                && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return 0;
        }
    }

    public static Task<OfficeDocumentData> LoadAsync(string filePath, CancellationToken ct)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            string ext = Path.GetExtension(filePath).ToLowerInvariant();
            bool hasShellHandler = ShellPreviewHandlerHost.HasPreviewHandler(ext);

            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);

            var (title, author, lastModBy) = ReadCoreProperties(zip);
            var (pages, slides, words) = ReadAppProperties(zip);

            ct.ThrowIfCancellationRequested();

            return ext switch
            {
                ".docx" => ReadDocx(zip, title, author, lastModBy, pages, words, hasShellHandler, ct),
                ".xlsx" => ReadXlsx(zip, title, author, lastModBy, hasShellHandler, ct),
                ".pptx" => ReadPptx(zip, title, author, lastModBy, slides, hasShellHandler, ct),
                _ => new OfficeDocumentData("Office Document", title, author, lastModBy, null, string.Empty, false, hasShellHandler),
            };
        }, ct);
    }

    /// <summary>
    /// Lazily decodes a single embedded image from an OpenXML zip package (.pptx/.docx)
    /// capped strictly to viewport bounds via WIC so large decks never hold all images in RAM.
    /// </summary>
    public static async Task<(byte[] BgraPixels, int Width, int Height)?> LoadEmbeddedMediaImageAsync(
        string packagePath,
        string entryFullName,
        int maxPixelWidth,
        int maxPixelHeight,
        CancellationToken ct)
    {
        byte[]? rawBytes = await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            using var fs = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);
            var entry = zip.GetEntry(entryFullName);
            if (entry is null || entry.Length <= 0 || entry.Length > 40 * 1024 * 1024) return null;

            using var s = entry.Open();
            using var ms = new MemoryStream((int)entry.Length);
            s.CopyTo(ms);
            return ms.ToArray();
        }, ct).ConfigureAwait(false);

        if (rawBytes is null || rawBytes.Length == 0) return null;
        ct.ThrowIfCancellationRequested();

        using var ras = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(ras.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(rawBytes);
            await writer.StoreAsync().AsTask(ct).ConfigureAwait(false);
        }

        ras.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(ras).AsTask(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        var (scaledW, scaledH) = ImagePreviewDecoder.ComputeCappedDimensions(
            (int)decoder.PixelWidth,
            (int)decoder.PixelHeight,
            Math.Max(64, maxPixelWidth),
            Math.Max(64, maxPixelHeight));

        var transform = new BitmapTransform
        {
            ScaledWidth = (uint)scaledW,
            ScaledHeight = (uint)scaledH,
            InterpolationMode = BitmapInterpolationMode.Fant,
        };

        var pixelData = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            transform,
            ExifOrientationMode.RespectExifOrientation,
            ColorManagementMode.ColorManageToSRgb).AsTask(ct).ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();
        return (pixelData.DetachPixelData(), scaledW, scaledH);
    }

    private static (string? Title, string? Author, string? LastModBy) ReadCoreProperties(ZipArchive zip)
    {
        var entry = zip.GetEntry("docProps/core.xml");
        if (entry is null) return (null, null, null);

        try
        {
            using var stream = entry.Open();
            var doc = XDocument.Load(stream);
            XNamespace dc = "http://purl.org/dc/elements/1.1/";
            XNamespace cp = "http://schemas.openxmlformats.org/package/2006/metadata/core-properties";

            string? title = doc.Root?.Element(dc + "title")?.Value;
            string? creator = doc.Root?.Element(dc + "creator")?.Value;
            string? lastMod = doc.Root?.Element(cp + "lastModifiedBy")?.Value;

            return (
                string.IsNullOrWhiteSpace(title) ? null : title.Trim(),
                string.IsNullOrWhiteSpace(creator) ? null : creator.Trim(),
                string.IsNullOrWhiteSpace(lastMod) ? null : lastMod.Trim());
        }
        catch
        {
            return (null, null, null);
        }
    }

    private static (int? Pages, int? Slides, int? Words) ReadAppProperties(ZipArchive zip)
    {
        var entry = zip.GetEntry("docProps/app.xml");
        if (entry is null) return (null, null, null);

        try
        {
            using var stream = entry.Open();
            var doc = XDocument.Load(stream);
            var root = doc.Root;
            if (root is null) return (null, null, null);

            var ns = root.GetDefaultNamespace();
            int? pages = int.TryParse(root.Element(ns + "Pages")?.Value, out int p) ? p : null;
            int? slides = int.TryParse(root.Element(ns + "Slides")?.Value, out int s) ? s : null;
            int? words = int.TryParse(root.Element(ns + "Words")?.Value, out int w) ? w : null;
            return (pages, slides, words);
        }
        catch
        {
            return (null, null, null);
        }
    }

    private static OfficeDocumentData ReadDocx(
        ZipArchive zip,
        string? title,
        string? author,
        string? lastModBy,
        int? pages,
        int? words,
        bool hasShellHandler,
        CancellationToken ct)
    {
        var sb = new StringBuilder();
        bool truncated = false;
        var entry = zip.GetEntry("word/document.xml");
        if (entry is not null)
        {
            using var stream = entry.Open();
            var doc = XDocument.Load(stream);
            XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

            foreach (var para in doc.Descendants(w + "p"))
            {
                ct.ThrowIfCancellationRequested();
                string line = string.Concat(para.Descendants(w + "t").Select(t => t.Value));
                if (!string.IsNullOrWhiteSpace(line) || sb.Length > 0)
                {
                    sb.AppendLine(line);
                }
                if (sb.Length >= MaxPreviewChars)
                {
                    truncated = true;
                    break;
                }
            }
        }

        var mediaPaths = zip.Entries
            .Where(e => e.FullName.StartsWith("word/media/", StringComparison.OrdinalIgnoreCase)
                     && SupportedEmbeddedImageExts.Contains(Path.GetExtension(e.FullName)))
            .OrderBy(e => e.FullName, StringComparer.OrdinalIgnoreCase)
            .Select(e => e.FullName)
            .Take(8)
            .ToList();

        var parts = new List<string>();
        if (pages is > 0) parts.Add($"{pages} {(pages == 1 ? "page" : "pages")}");
        if (words is > 0) parts.Add($"{words:N0} words");
        if (mediaPaths.Count > 0) parts.Add($"{mediaPaths.Count} {(mediaPaths.Count == 1 ? "image" : "images")}");

        return new OfficeDocumentData(
            DocumentKind: "Word Document",
            Title: title,
            Author: author,
            LastModifiedBy: lastModBy,
            UnitCountLabel: parts.Count > 0 ? string.Join(" · ", parts) : null,
            PreviewText: sb.ToString().Trim(),
            IsTruncated: truncated,
            CanUseShellPreviewHandler: hasShellHandler,
            EmbeddedImagePaths: mediaPaths);
    }

    private static OfficeDocumentData ReadXlsx(
        ZipArchive zip,
        string? title,
        string? author,
        string? lastModBy,
        bool hasShellHandler,
        CancellationToken ct)
    {
        var sharedStrings = new List<string>();
        var ssEntry = zip.GetEntry("xl/sharedStrings.xml");
        if (ssEntry is not null)
        {
            using var stream = ssEntry.Open();
            var doc = XDocument.Load(stream);
            var ns = doc.Root?.GetDefaultNamespace() ?? XNamespace.None;
            foreach (var si in doc.Descendants(ns + "si"))
            {
                ct.ThrowIfCancellationRequested();
                sharedStrings.Add(string.Concat(si.Descendants(ns + "t").Select(t => t.Value)));
            }
        }

        var sheetNames = new List<string>();
        var wbEntry = zip.GetEntry("xl/workbook.xml");
        if (wbEntry is not null)
        {
            using var stream = wbEntry.Open();
            var doc = XDocument.Load(stream);
            var ns = doc.Root?.GetDefaultNamespace() ?? XNamespace.None;
            foreach (var sheet in doc.Descendants(ns + "sheet"))
            {
                string? name = sheet.Attribute("name")?.Value;
                if (!string.IsNullOrWhiteSpace(name)) sheetNames.Add(name);
            }
        }

        var sheetEntries = zip.Entries
            .Where(e => e.FullName.StartsWith("xl/worksheets/sheet", StringComparison.OrdinalIgnoreCase)
                     && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => ExtractTrailingNumber(e.FullName))
            .ToList();

        var sb = new StringBuilder();
        bool truncated = false;

        for (int sIdx = 0; sIdx < sheetEntries.Count && sIdx < 5; sIdx++)
        {
            ct.ThrowIfCancellationRequested();
            string header = sIdx < sheetNames.Count ? sheetNames[sIdx] : $"Sheet {sIdx + 1}";
            if (sb.Length > 0) sb.AppendLine();
            sb.AppendLine($"── {header} ──");

            using var stream = sheetEntries[sIdx].Open();
            var doc = XDocument.Load(stream);
            var ns = doc.Root?.GetDefaultNamespace() ?? XNamespace.None;

            int rowCount = 0;
            foreach (var row in doc.Descendants(ns + "row"))
            {
                ct.ThrowIfCancellationRequested();
                if (rowCount++ >= 80)
                {
                    truncated = true;
                    break;
                }

                var cells = new List<string>();
                foreach (var c in row.Elements(ns + "c").Take(24))
                {
                    string? type = c.Attribute("t")?.Value;
                    string val = c.Element(ns + "v")?.Value
                              ?? c.Element(ns + "is")?.Value
                              ?? string.Empty;

                    if (type == "s" && int.TryParse(val, out int ssIndex) && ssIndex >= 0 && ssIndex < sharedStrings.Count)
                    {
                        val = sharedStrings[ssIndex];
                    }
                    else if (type == "b")
                    {
                        val = val == "1" ? "TRUE" : "FALSE";
                    }

                    cells.Add(val.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' '));
                }

                if (cells.Any(x => !string.IsNullOrEmpty(x)))
                {
                    sb.AppendLine(string.Join("\t", cells));
                }

                if (sb.Length >= MaxPreviewChars)
                {
                    truncated = true;
                    break;
                }
            }

            if (truncated) break;
        }

        int totalSheets = Math.Max(sheetNames.Count, sheetEntries.Count);
        string? unitLabel = totalSheets > 0 ? $"{totalSheets} {(totalSheets == 1 ? "sheet" : "sheets")}" : null;

        return new OfficeDocumentData(
            DocumentKind: "Excel Workbook",
            Title: title,
            Author: author,
            LastModifiedBy: lastModBy,
            UnitCountLabel: unitLabel,
            PreviewText: sb.ToString().TrimEnd(),
            IsTruncated: truncated || sheetEntries.Count > 5,
            CanUseShellPreviewHandler: hasShellHandler);
    }

    private static OfficeDocumentData ReadPptx(
        ZipArchive zip,
        string? title,
        string? author,
        string? lastModBy,
        int? slidesCountProp,
        bool hasShellHandler,
        CancellationToken ct)
    {
        var slideEntries = zip.Entries
            .Where(e => e.FullName.StartsWith("ppt/slides/slide", StringComparison.OrdinalIgnoreCase)
                     && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => ExtractTrailingNumber(e.FullName))
            .ToList();

        XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
        XNamespace p = "http://schemas.openxmlformats.org/presentationml/2006/main";
        XNamespace r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

        var slideList = new List<PptSlideInfo>(slideEntries.Count);

        for (int i = 0; i < slideEntries.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var slideEntry = slideEntries[i];
            string slideFileName = Path.GetFileName(slideEntry.FullName);

            // Parse per-slide relationships to locate embedded slide images (ppt/media/*).
            var relMap = ReadSlideRelationships(zip, $"ppt/slides/_rels/{slideFileName}.rels");

            using var stream = slideEntry.Open();
            var doc = XDocument.Load(stream);

            // Detect slide background solid RGB hex if defined
            string? bgHex = doc.Descendants(p + "bg")
                .Descendants(a + "srgbClr")
                .Select(el => el.Attribute("val")?.Value)
                .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

            // Collect slide images referenced via <a:blip r:embed="rId..."/>
            var mediaList = new List<string>();
            var seenMedia = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var blip in doc.Descendants(a + "blip"))
            {
                string? relId = blip.Attribute(r + "embed")?.Value;
                if (!string.IsNullOrEmpty(relId)
                    && relMap.TryGetValue(relId, out string? targetPath)
                    && SupportedEmbeddedImageExts.Contains(Path.GetExtension(targetPath))
                    && zip.GetEntry(targetPath) is not null
                    && seenMedia.Add(targetPath))
                {
                    mediaList.Add(targetPath);
                }
            }

            // Extract slide title and body text cleanly
            string slideTitle = string.Empty;
            var bodyLines = new List<string>();

            foreach (var sp in doc.Descendants(p + "sp"))
            {
                string? phType = sp.Descendants(p + "ph").FirstOrDefault()?.Attribute("type")?.Value;
                bool isTitlePlaceholder = phType is "title" or "ctrTitle";

                var lines = new List<string>();
                foreach (var para in sp.Descendants(a + "p"))
                {
                    string line = string.Concat(para.Descendants(a + "t").Select(t => t.Value)).Trim();
                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        lines.Add(line);
                    }
                }

                if (lines.Count == 0) continue;

                if (isTitlePlaceholder && string.IsNullOrEmpty(slideTitle))
                {
                    slideTitle = string.Join(" ", lines);
                }
                else
                {
                    bodyLines.AddRange(lines);
                }
            }

            // If no explicit title placeholder, promote first short line as title
            if (string.IsNullOrEmpty(slideTitle) && bodyLines.Count > 0)
            {
                slideTitle = bodyLines[0];
                bodyLines.RemoveAt(0);
            }

            slideList.Add(new PptSlideInfo(
                SlideNumber: i + 1,
                Title: string.IsNullOrWhiteSpace(slideTitle) ? $"Slide {i + 1}" : slideTitle,
                BodyLines: bodyLines,
                MediaEntryPaths: mediaList,
                BackgroundHex: bgHex));
        }

        int count = slidesCountProp ?? slideEntries.Count;
        string? unitLabel = count > 0 ? $"{count} {(count == 1 ? "slide" : "slides")}" : null;

        return new OfficeDocumentData(
            DocumentKind: "PowerPoint Presentation",
            Title: title,
            Author: author,
            LastModifiedBy: lastModBy,
            UnitCountLabel: unitLabel,
            PreviewText: string.Empty,
            IsTruncated: false,
            CanUseShellPreviewHandler: hasShellHandler,
            Slides: slideList);
    }

    private static Dictionary<string, string> ReadSlideRelationships(ZipArchive zip, string relsPath)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var entry = zip.GetEntry(relsPath);
        if (entry is null) return map;

        try
        {
            using var stream = entry.Open();
            var doc = XDocument.Load(stream);
            var ns = doc.Root?.GetDefaultNamespace() ?? XNamespace.None;

            foreach (var rel in doc.Descendants(ns + "Relationship"))
            {
                string? id = rel.Attribute("Id")?.Value;
                string? target = rel.Attribute("Target")?.Value;
                if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(target)) continue;

                // Normalize relative OpenXML targets like "../media/image1.png" -> "ppt/media/image1.png"
                string normalized = target.Replace('\\', '/');
                if (normalized.StartsWith("../", StringComparison.Ordinal))
                {
                    normalized = "ppt/" + normalized[3..];
                }
                else if (normalized.StartsWith("/", StringComparison.Ordinal))
                {
                    normalized = normalized.TrimStart('/');
                }
                else if (!normalized.StartsWith("ppt/", StringComparison.OrdinalIgnoreCase))
                {
                    normalized = "ppt/slides/" + normalized;
                }

                map[id] = normalized;
            }
        }
        catch
        {
            // Ignore malformed rels.
        }

        return map;
    }

    private static int ExtractTrailingNumber(string path)
    {
        var match = TrailingDigitsRegex().Match(path);
        return match.Success && int.TryParse(match.Groups[1].Value, out int n) ? n : int.MaxValue;
    }

    [GeneratedRegex(@"(\d+)\.xml$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingDigitsRegex();
}
