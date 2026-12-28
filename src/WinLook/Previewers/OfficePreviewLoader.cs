using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using WinLook.Models;

namespace WinLook.Previewers;

/// <summary>
/// Lightweight OpenXML metadata, spreadsheet grid, and visual slide/media previewer for
/// .docx/.docm, .xlsx/.xlsm, and .pptx/.pptm/.ppsx using System.IO.Compression + XDocument directly.
/// </summary>
public static partial class OfficePreviewLoader
{
    private const int MaxPreviewChars = 120_000;
    private const int MaxSheetRows = 500;
    private const int MaxSheetCols = 26;
    private const int FallbackBlocksPerWordPage = 32;

    private static readonly HashSet<string> SupportedEmbeddedImageExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".tif", ".tiff"
    };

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
                ".docx" or ".docm" => ReadDocx(zip, title, author, lastModBy, pages, words, hasShellHandler, ct),
                ".xlsx" or ".xlsm" => ReadXlsx(zip, title, author, lastModBy, hasShellHandler, ct),
                ".pptx" or ".pptm" or ".ppsx" => ReadPptx(zip, title, author, lastModBy, slides, hasShellHandler, ct),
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
        int? pagesProp,
        int? words,
        bool hasShellHandler,
        CancellationToken ct)
    {
        var relMap = ReadWordRelationships(zip, "word/_rels/document.xml.rels");
        var pages = new List<WordPageInfo>();
        var currentBlocks = new List<WordBlockInfo>();
        int totalImages = 0;
        bool hasExplicitPageBreaks = false;

        var entry = FindZipEntryIgnoreCase(zip, "word/document.xml");
        if (entry is not null)
        {
            using var stream = entry.Open();
            var doc = XDocument.Load(stream);
            XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
            XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
            XNamespace r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
            XNamespace v = "urn:schemas-microsoft-com:vml";

            var body = doc.Root?.Element(w + "body");
            if (body is not null)
            {
                void FlushPage()
                {
                    if (currentBlocks.Count > 0)
                    {
                        pages.Add(new WordPageInfo(pages.Count + 1, currentBlocks.ToList()));
                        currentBlocks.Clear();
                    }
                }

                foreach (var child in body.Elements())
                {
                    ct.ThrowIfCancellationRequested();

                    if (child.Name == w + "p")
                    {
                        string? styleVal = child.Element(w + "pPr")?.Element(w + "pStyle")?.Attribute(w + "val")?.Value;
                        var kind = ClassifyWordParagraphStyle(styleVal);

                        var textBuilder = new StringBuilder();
                        bool brokeMidParagraph = false;

                        foreach (var node in child.Descendants())
                        {
                            if (node.Name == w + "lastRenderedPageBreak"
                                || (node.Name == w + "br" && string.Equals(node.Attribute(w + "type")?.Value, "page", StringComparison.OrdinalIgnoreCase)))
                            {
                                hasExplicitPageBreaks = true;
                                string beforeText = textBuilder.ToString().Trim();
                                if (!string.IsNullOrEmpty(beforeText))
                                {
                                    currentBlocks.Add(new WordBlockInfo(kind, beforeText));
                                    textBuilder.Clear();
                                }
                                FlushPage();
                                brokeMidParagraph = true;
                            }
                            else if (node.Name == w + "t")
                            {
                                textBuilder.Append(node.Value);
                            }
                            else if (node.Name == w + "tab")
                            {
                                textBuilder.Append("    ");
                            }
                            else if (node.Name == w + "br" && node.Attribute(w + "type") is null)
                            {
                                textBuilder.Append('\n');
                            }
                            else if (node.Name == a + "blip")
                            {
                                string? relId = node.Attribute(r + "embed")?.Value;
                                if (TryResolveWordMedia(zip, relMap, relId, out string? mediaPath))
                                {
                                    string preImgText = textBuilder.ToString().Trim();
                                    if (!string.IsNullOrEmpty(preImgText))
                                    {
                                        currentBlocks.Add(new WordBlockInfo(kind, preImgText));
                                        textBuilder.Clear();
                                    }
                                    currentBlocks.Add(new WordBlockInfo(WordBlockKind.Image, string.Empty, MediaEntryPath: mediaPath));
                                    totalImages++;
                                }
                            }
                            else if (node.Name == v + "imagedata")
                            {
                                string? relId = node.Attribute(r + "id")?.Value;
                                if (TryResolveWordMedia(zip, relMap, relId, out string? mediaPath))
                                {
                                    currentBlocks.Add(new WordBlockInfo(WordBlockKind.Image, string.Empty, MediaEntryPath: mediaPath));
                                    totalImages++;
                                }
                            }
                        }

                        string remaining = textBuilder.ToString().Trim();
                        if (!string.IsNullOrEmpty(remaining))
                        {
                            currentBlocks.Add(new WordBlockInfo(kind, remaining));
                        }

                        // Soft fallback pagination only when the document has no Word-saved page breaks at all.
                        if (!hasExplicitPageBreaks && !brokeMidParagraph && currentBlocks.Count >= FallbackBlocksPerWordPage)
                        {
                            FlushPage();
                        }
                    }
                    else if (child.Name == w + "tbl")
                    {
                        foreach (var tr in child.Elements(w + "tr").Take(80))
                        {
                            var cells = tr.Elements(w + "tc")
                                .Select(tc => string.Concat(tc.Descendants(w + "t").Select(t => t.Value)).Trim())
                                .ToList();

                            if (cells.Any(c => !string.IsNullOrEmpty(c)))
                            {
                                currentBlocks.Add(new WordBlockInfo(
                                    WordBlockKind.TableRow,
                                    string.Join("  |  ", cells),
                                    TableCells: cells));
                            }

                            if (!hasExplicitPageBreaks && currentBlocks.Count >= FallbackBlocksPerWordPage)
                            {
                                FlushPage();
                            }
                        }
                    }

                    if (pages.Count >= 100) break;
                }

                FlushPage();
            }
        }

        if (pages.Count == 0)
        {
            pages.Add(new WordPageInfo(1, new WordBlockInfo[] { new(WordBlockKind.Paragraph, "(Empty document)") }));
        }

        int displayPageCount = pages.Count;
        var parts = new List<string> { $"{displayPageCount} {(displayPageCount == 1 ? "page" : "pages")}" };
        if (words is > 0) parts.Add($"{words:N0} words");
        if (totalImages > 0) parts.Add($"{totalImages} {(totalImages == 1 ? "image" : "images")}");

        return new OfficeDocumentData(
            DocumentKind: "Word Document",
            Title: title,
            Author: author,
            LastModifiedBy: lastModBy,
            UnitCountLabel: string.Join(" · ", parts),
            PreviewText: string.Empty,
            IsTruncated: pages.Count >= 100,
            CanUseShellPreviewHandler: hasShellHandler,
            WordPages: pages);
    }

    private static WordBlockKind ClassifyWordParagraphStyle(string? styleVal)
    {
        if (string.IsNullOrWhiteSpace(styleVal)) return WordBlockKind.Paragraph;
        if (styleVal.Equals("Title", StringComparison.OrdinalIgnoreCase)
            || styleVal.StartsWith("Heading1", StringComparison.OrdinalIgnoreCase)
            || styleVal.Equals("Heading 1", StringComparison.OrdinalIgnoreCase))
            return WordBlockKind.Heading1;
        if (styleVal.Equals("Subtitle", StringComparison.OrdinalIgnoreCase)
            || styleVal.StartsWith("Heading2", StringComparison.OrdinalIgnoreCase)
            || styleVal.Equals("Heading 2", StringComparison.OrdinalIgnoreCase))
            return WordBlockKind.Heading2;
        if (styleVal.StartsWith("Heading", StringComparison.OrdinalIgnoreCase))
            return WordBlockKind.Heading3;
        return WordBlockKind.Paragraph;
    }

    private static bool TryResolveWordMedia(
        ZipArchive zip,
        Dictionary<string, string> relMap,
        string? relId,
        out string? mediaPath)
    {
        mediaPath = null;
        if (string.IsNullOrEmpty(relId) || !relMap.TryGetValue(relId, out string? target))
        {
            return false;
        }
        if (!SupportedEmbeddedImageExts.Contains(Path.GetExtension(target)))
        {
            return false;
        }
        var found = FindZipEntryIgnoreCase(zip, target);
        if (found is null) return false;
        mediaPath = found.FullName;
        return true;
    }

    private static Dictionary<string, string> ReadWordRelationships(ZipArchive zip, string relsPath)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var entry = FindZipEntryIgnoreCase(zip, relsPath);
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

                string normalized = target.Replace('\\', '/').TrimStart('/');
                if (!normalized.StartsWith("word/", StringComparison.OrdinalIgnoreCase))
                {
                    normalized = "word/" + normalized;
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

    private static OfficeDocumentData ReadXlsx(
        ZipArchive zip,
        string? title,
        string? author,
        string? lastModBy,
        bool hasShellHandler,
        CancellationToken ct)
    {
        var sharedStrings = new List<string>();
        var ssEntry = FindZipEntryIgnoreCase(zip, "xl/sharedStrings.xml");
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

        // Resolve exact worksheet paths from xl/workbook.xml + xl/_rels/workbook.xml.rels
        // (supports Google Sheets, LibreOffice, openpyxl, and non-standard sheet filenames).
        var relMap = ReadWorkbookRelationships(zip, "xl/_rels/workbook.xml.rels");
        var resolvedSheets = new List<(string Name, ZipArchiveEntry Entry)>();

        var wbEntry = FindZipEntryIgnoreCase(zip, "xl/workbook.xml");
        if (wbEntry is not null)
        {
            using var stream = wbEntry.Open();
            var doc = XDocument.Load(stream);
            var ns = doc.Root?.GetDefaultNamespace() ?? XNamespace.None;
            XNamespace r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

            foreach (var sheet in doc.Descendants(ns + "sheet"))
            {
                string name = sheet.Attribute("name")?.Value ?? $"Sheet {resolvedSheets.Count + 1}";
                string? relId = sheet.Attribute(r + "id")?.Value;
                if (!string.IsNullOrEmpty(relId) && relMap.TryGetValue(relId, out string? target))
                {
                    var entry = FindZipEntryIgnoreCase(zip, target);
                    if (entry is not null)
                    {
                        resolvedSheets.Add((name, entry));
                    }
                }
            }
        }

        if (resolvedSheets.Count == 0)
        {
            int idx = 1;
            foreach (var e in zip.Entries
                .Where(e => e.FullName.StartsWith("xl/worksheets/", StringComparison.OrdinalIgnoreCase)
                         && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => ExtractTrailingNumber(e.FullName)))
            {
                resolvedSheets.Add(($"Sheet {idx++}", e));
            }
        }

        var sheets = new List<SpreadsheetSheetData>(Math.Min(resolvedSheets.Count, 12));
        for (int sIdx = 0; sIdx < resolvedSheets.Count && sIdx < 12; sIdx++)
        {
            ct.ThrowIfCancellationRequested();
            var (sheetName, entry) = resolvedSheets[sIdx];
            sheets.Add(ParseWorksheetGrid(sheetName, entry, sharedStrings, ct));
        }

        string? unitLabel = resolvedSheets.Count > 0
            ? $"{resolvedSheets.Count} {(resolvedSheets.Count == 1 ? "sheet" : "sheets")}"
            : null;

        return new OfficeDocumentData(
            DocumentKind: "Excel Workbook",
            Title: title,
            Author: author,
            LastModifiedBy: lastModBy,
            UnitCountLabel: unitLabel,
            PreviewText: string.Empty,
            IsTruncated: resolvedSheets.Count > 12,
            CanUseShellPreviewHandler: hasShellHandler,
            Sheets: sheets);
    }

    private static SpreadsheetSheetData ParseWorksheetGrid(
        string sheetName,
        ZipArchiveEntry entry,
        List<string> sharedStrings,
        CancellationToken ct)
    {
        using var stream = entry.Open();
        var doc = XDocument.Load(stream);
        var ns = doc.Root?.GetDefaultNamespace() ?? XNamespace.None;

        var rawRows = new List<Dictionary<int, string>>();
        int maxCol = 0;
        bool truncated = false;

        foreach (var row in doc.Descendants(ns + "row"))
        {
            ct.ThrowIfCancellationRequested();
            if (rawRows.Count >= MaxSheetRows)
            {
                truncated = true;
                break;
            }

            var rowDict = new Dictionary<int, string>();
            int fallbackCol = 0;

            foreach (var c in row.Elements(ns + "c"))
            {
                string? cellRef = c.Attribute("r")?.Value;
                int colIdx = !string.IsNullOrEmpty(cellRef) ? ParseColumnIndex(cellRef) : fallbackCol;
                fallbackCol = colIdx + 1;

                if (colIdx < 0 || colIdx >= MaxSheetCols) continue;

                string? type = c.Attribute("t")?.Value;
                string val = string.Empty;

                if (type == "inlineStr")
                {
                    var isEl = c.Element(ns + "is");
                    if (isEl is not null)
                    {
                        val = string.Concat(isEl.Descendants(ns + "t").Select(t => t.Value));
                    }
                }
                else
                {
                    val = c.Element(ns + "v")?.Value ?? string.Empty;
                    if (type == "s" && int.TryParse(val, out int ssIdx) && ssIdx >= 0 && ssIdx < sharedStrings.Count)
                    {
                        val = sharedStrings[ssIdx];
                    }
                    else if (type == "b")
                    {
                        val = val == "1" ? "TRUE" : "FALSE";
                    }
                }

                val = val.Replace('\r', ' ').Replace('\n', ' ').Trim();
                if (!string.IsNullOrEmpty(val))
                {
                    rowDict[colIdx] = val;
                    if (colIdx + 1 > maxCol) maxCol = colIdx + 1;
                }
            }

            if (rowDict.Count > 0)
            {
                rawRows.Add(rowDict);
            }
        }

        int colCount = Math.Clamp(maxCol, 1, MaxSheetCols);
        var colWidths = new int[colCount];
        for (int c = 0; c < colCount; c++) colWidths[c] = 88;

        var rows = new List<string[]>(rawRows.Count);
        for (int rIdx = 0; rIdx < rawRows.Count; rIdx++)
        {
            var dict = rawRows[rIdx];
            var arr = new string[colCount];
            for (int c = 0; c < colCount; c++)
            {
                string val = dict.TryGetValue(c, out string? v) ? v : string.Empty;
                arr[c] = val;
                if (rIdx < 40 && val.Length > 0)
                {
                    int est = Math.Clamp(val.Length * 8 + 20, 88, 240);
                    if (est > colWidths[c]) colWidths[c] = est;
                }
            }
            rows.Add(arr);
        }

        return new SpreadsheetSheetData(sheetName, colCount, rows.Count, truncated, colWidths, rows);
    }

    private static int ParseColumnIndex(string cellRef)
    {
        int col = 0;
        for (int i = 0; i < cellRef.Length; i++)
        {
            char ch = cellRef[i];
            if (ch is >= 'A' and <= 'Z')
            {
                col = col * 26 + (ch - 'A' + 1);
            }
            else if (ch is >= 'a' and <= 'z')
            {
                col = col * 26 + (ch - 'a' + 1);
            }
            else
            {
                break;
            }
        }
        return col - 1;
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

        var thumbEntry = FindZipEntryIgnoreCase(zip, "docProps/thumbnail.jpeg")
                      ?? FindZipEntryIgnoreCase(zip, "docProps/thumbnail.png");

        var slideList = new List<PptSlideInfo>(slideEntries.Count);

        for (int i = 0; i < slideEntries.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var slideEntry = slideEntries[i];
            string slideFileName = Path.GetFileName(slideEntry.FullName);

            var relMap = ReadSlideRelationships(zip, $"ppt/slides/_rels/{slideFileName}.rels");

            using var stream = slideEntry.Open();
            var doc = XDocument.Load(stream);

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
                    && FindZipEntryIgnoreCase(zip, targetPath) is { } foundMedia
                    && seenMedia.Add(foundMedia.FullName))
                {
                    mediaList.Add(foundMedia.FullName);
                }
            }

            // If Slide 1 has no direct raster media, use the package's rendered Slide 1 thumbnail if present.
            if (i == 0 && mediaList.Count == 0 && thumbEntry is not null)
            {
                mediaList.Add(thumbEntry.FullName);
            }

            // Extract title, body shapes, grouped shapes, and table rows cleanly.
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

            // Extract text inside PowerPoint tables (<a:tbl>)
            foreach (var tbl in doc.Descendants(a + "tbl"))
            {
                foreach (var tr in tbl.Elements(a + "tr"))
                {
                    var cells = tr.Elements(a + "tc")
                        .Select(tc => string.Concat(tc.Descendants(a + "t").Select(t => t.Value)).Trim())
                        .Where(s => !string.IsNullOrEmpty(s))
                        .ToList();
                    if (cells.Count > 0)
                    {
                        bodyLines.Add(string.Join("  |  ", cells));
                    }
                }
            }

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

    private static ZipArchiveEntry? FindZipEntryIgnoreCase(ZipArchive zip, string path)
    {
        return zip.GetEntry(path)
            ?? zip.Entries.FirstOrDefault(e => e.FullName.Equals(path, StringComparison.OrdinalIgnoreCase));
    }

    private static Dictionary<string, string> ReadWorkbookRelationships(ZipArchive zip, string relsPath)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var entry = FindZipEntryIgnoreCase(zip, relsPath);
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

                string normalized = target.Replace('\\', '/').TrimStart('/');
                if (!normalized.StartsWith("xl/", StringComparison.OrdinalIgnoreCase))
                {
                    normalized = "xl/" + normalized;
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

    private static Dictionary<string, string> ReadSlideRelationships(ZipArchive zip, string relsPath)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var entry = FindZipEntryIgnoreCase(zip, relsPath);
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
