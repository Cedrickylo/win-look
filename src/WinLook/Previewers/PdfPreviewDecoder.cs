using System.Runtime.InteropServices.WindowsRuntime;
using Docnet.Core;
using Docnet.Core.Models;
using Docnet.Core.Readers;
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
/// Lazy-loaded PDF viewport renderer.
/// Primary: PDFium (Docnet.Core) rendering strictly the requested single page at viewport bounds.
/// Fallback: Native Windows.Data.Pdf.PdfDocument (Direct2D) if PDFium fails (e.g. non-ASCII path or unusual PDF).
/// Disposes all document handles immediately on close or file switch.
/// </summary>
public sealed class PdfPreviewSession : IDisposable
{
    private readonly object _gate = new();
    private IDocReader? _docReader;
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

        int cappedW = Math.Clamp(maxPixelWidth, 320, 2400);
        int cappedH = Math.Clamp(maxPixelHeight, 320, 2400);

        // 1. Primary: PDFium via Docnet.Core (note: Docnet requires dimOne <= dimTwo!).
        try
        {
            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    ReleaseReadersLocked();

                    _maxWidth = cappedW;
                    _maxHeight = cappedH;

                    int dimOne = Math.Min(cappedW, cappedH);
                    int dimTwo = Math.Max(cappedW, cappedH);
                    _docReader = DocLib.Instance.GetDocReader(filePath, new PageDimensions(dimOne, dimTwo));
                    PageCount = _docReader.GetPageCount();
                    CurrentPageIndex = 0;

                    if (PageCount <= 0)
                    {
                        throw new InvalidOperationException("PDF document contains no pages.");
                    }

                    return RenderPdfiumPageLocked(0, ct);
                }
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // 2. Seamless fallback: Native Windows.Data.Pdf.PdfDocument.
            ct.ThrowIfCancellationRequested();
            lock (_gate)
            {
                ReleaseReadersLocked();
                _maxWidth = cappedW;
                _maxHeight = cappedH;
            }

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
                PageCount = (int)pdfDoc.PageCount;
                CurrentPageIndex = 0;
            }

            return await RenderWinRtPageAsync(pdfDoc, 0, cappedW, cappedH, ct).ConfigureAwait(false);
        }
    }

    public async Task<PdfPageRenderResult?> RenderPageAsync(int pageIndex, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        PdfDocument? winRtDoc;
        int maxW, maxH, clamped;

        lock (_gate)
        {
            if (_disposed || PageCount <= 0) return null;
            clamped = Math.Clamp(pageIndex, 0, PageCount - 1);
            CurrentPageIndex = clamped;
            winRtDoc = _winRtDoc;
            maxW = _maxWidth;
            maxH = _maxHeight;

            if (_docReader is not null)
            {
                // Run PDFium render on background thread below.
                winRtDoc = null;
            }
        }

        if (winRtDoc is not null)
        {
            return await RenderWinRtPageAsync(winRtDoc, clamped, maxW, maxH, ct).ConfigureAwait(false);
        }

        return await Task.Run<PdfPageRenderResult?>(() =>
        {
            ct.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (_disposed || _docReader is null || PageCount <= 0) return null;
                return RenderPdfiumPageLocked(clamped, ct);
            }
        }, ct).ConfigureAwait(false);
    }

    private PdfPageRenderResult RenderPdfiumPageLocked(int pageIndex, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_docReader is null) throw new ObjectDisposedException(nameof(PdfPreviewSession));

        using IPageReader pageReader = _docReader.GetPageReader(pageIndex);
        ct.ThrowIfCancellationRequested();

        int width = pageReader.GetPageWidth();
        int height = pageReader.GetPageHeight();
        byte[] rawBgra = pageReader.GetImage(RenderFlags.RenderAnnotations);

        CompositeOntoWhitePaper(rawBgra);
        return new PdfPageRenderResult(pageIndex, PageCount, width, height, rawBgra);
    }

    private async Task<PdfPageRenderResult> RenderWinRtPageAsync(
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

    private static void CompositeOntoWhitePaper(byte[] bgra)
    {
        for (int i = 0; i + 3 < bgra.Length; i += 4)
        {
            byte a = bgra[i + 3];
            if (a == 255) continue;
            if (a == 0)
            {
                bgra[i] = 255;
                bgra[i + 1] = 255;
                bgra[i + 2] = 255;
                bgra[i + 3] = 255;
            }
            else
            {
                int invA = 255 - a;
                bgra[i] = (byte)((bgra[i] * a + 255 * invA) / 255);
                bgra[i + 1] = (byte)((bgra[i + 1] * a + 255 * invA) / 255);
                bgra[i + 2] = (byte)((bgra[i + 2] * a + 255 * invA) / 255);
                bgra[i + 3] = 255;
            }
        }
    }

    private void ReleaseReadersLocked()
    {
        _docReader?.Dispose();
        _docReader = null;
        _winRtDoc = null;
        PageCount = 0;
        CurrentPageIndex = 0;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            ReleaseReadersLocked();
        }
    }
}
