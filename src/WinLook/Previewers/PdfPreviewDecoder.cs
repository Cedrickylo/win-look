using Windows.Data.Pdf;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace WinLook.Previewers;

public sealed record PdfPageRenderResult(
    int PageIndex,
    int PageCount,
    int Width,
    int Height,
    byte[] BgraPixels);

/// <summary>
/// Native Windows.Data.Pdf.PdfDocument (Direct2D) viewport renderer.
/// Renders strictly the requested single page at viewport bounds with zero bundled native PDF binaries.
/// </summary>
public sealed class PdfPreviewSession : IDisposable
{
    private readonly object _gate = new();
    private PdfDocument? _winRtDoc;
    private int _maxWidth;
    private int _maxHeight;
    private bool _disposed;

    public int PageCount { get; private set; }
    public int CurrentPageIndex { get; private set; }

    public async Task<PdfPageRenderResult> OpenAndRenderFirstPageAsync(
        string filePath,
        int maxPixelWidth,
        int maxPixelHeight,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        int cappedW = Math.Clamp(maxPixelWidth, 320, 2560);
        int cappedH = Math.Clamp(maxPixelHeight, 320, 2560);

        var storageFile = await StorageFile.GetFileFromPathAsync(filePath).AsTask(ct).ConfigureAwait(false);
        var pdfDoc = await PdfDocument.LoadFromFileAsync(storageFile).AsTask(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        if (pdfDoc.PageCount == 0)
        {
            throw new InvalidOperationException("PDF document contains no pages.");
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _winRtDoc = pdfDoc;
            _maxWidth = cappedW;
            _maxHeight = cappedH;
            PageCount = (int)pdfDoc.PageCount;
            CurrentPageIndex = 0;
        }

        return await RenderWinRtPageAsync(pdfDoc, 0, cappedW, cappedH, ct).ConfigureAwait(false);
    }

    public async Task<PdfPageRenderResult?> RenderPageAsync(int pageIndex, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        PdfDocument? winRtDoc;
        int maxW, maxH, clamped;

        lock (_gate)
        {
            if (_disposed || _winRtDoc is null || PageCount <= 0) return null;
            clamped = Math.Clamp(pageIndex, 0, PageCount - 1);
            CurrentPageIndex = clamped;
            winRtDoc = _winRtDoc;
            maxW = _maxWidth;
            maxH = _maxHeight;
        }

        return await RenderWinRtPageAsync(winRtDoc, clamped, maxW, maxH, ct).ConfigureAwait(false);
    }

    private static async Task<PdfPageRenderResult> RenderWinRtPageAsync(
        PdfDocument doc,
        int pageIndex,
        int maxWidth,
        int maxHeight,
        CancellationToken ct)
    {
        using var page = doc.GetPage((uint)pageIndex);
        var size = page.Size;
        double scale = Math.Min(maxWidth / Math.Max(1.0, size.Width), maxHeight / Math.Max(1.0, size.Height));
        uint destW = (uint)Math.Max(1, Math.Round(size.Width * scale));
        uint destH = (uint)Math.Max(1, Math.Round(size.Height * scale));

        using var stream = new InMemoryRandomAccessStream();
        var options = new PdfPageRenderOptions
        {
            DestinationWidth = destW,
            DestinationHeight = destH,
            BackgroundColor = Windows.UI.Color.FromArgb(255, 255, 255, 255),
        };

        await page.RenderToStreamAsync(stream, options).AsTask(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(ct).ConfigureAwait(false);
        var pixelData = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            new BitmapTransform(),
            ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage).AsTask(ct).ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();
        return new PdfPageRenderResult(
            pageIndex,
            (int)doc.PageCount,
            (int)decoder.PixelWidth,
            (int)decoder.PixelHeight,
            pixelData.DetachPixelData());
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _winRtDoc = null;
            PageCount = 0;
            CurrentPageIndex = 0;
        }
    }
}
