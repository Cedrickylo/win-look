using System.Runtime.InteropServices.WindowsRuntime;
using ImageMagick;
using Windows.Graphics.Imaging;
using Windows.Storage;
using WinLook.Models;

namespace WinLook.Previewers;

/// <summary>
/// Decodes images capped strictly to viewport pixel bounds via native Windows Imaging Component (WIC)
/// so large photos and camera RAWs never decode full raw buffers into RAM.
/// Falls back to Magick.NET-Q8 strictly on demand for unsupported formats (.psd, .xcf, or missing RAW codecs)
/// and disposes immediately after decoding.
/// </summary>
public static class ImagePreviewDecoder
{
    private static readonly HashSet<string> MagickPreferredExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".psd", ".xcf"
    };

    public static async Task<ImageDecodeResult> DecodeAsync(
        string filePath,
        int maxPixelWidth,
        int maxPixelHeight,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        maxPixelWidth = Math.Max(64, maxPixelWidth);
        maxPixelHeight = Math.Max(64, maxPixelHeight);

        string ext = Path.GetExtension(filePath);

        if (MagickPreferredExtensions.Contains(ext))
        {
            return await Task.Run(() => DecodeWithMagick(filePath, maxPixelWidth, maxPixelHeight, ct), ct).ConfigureAwait(false);
        }

        try
        {
            return await DecodeWithWicAsync(filePath, ext, maxPixelWidth, maxPixelHeight, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Fallback to Magick.NET-Q8 only when WIC cannot decode the file (e.g., missing camera RAW codec).
            ct.ThrowIfCancellationRequested();
            return await Task.Run(() => DecodeWithMagick(filePath, maxPixelWidth, maxPixelHeight, ct), ct).ConfigureAwait(false);
        }
    }

    private static async Task<ImageDecodeResult> DecodeWithWicAsync(
        string filePath,
        string ext,
        int maxPixelWidth,
        int maxPixelHeight,
        CancellationToken ct)
    {
        var storageFile = await StorageFile.GetFileFromPathAsync(filePath).AsTask(ct).ConfigureAwait(false);
        using var stream = await storageFile.OpenReadAsync().AsTask(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        int naturalW = (int)decoder.OrientedPixelWidth;
        int naturalH = (int)decoder.OrientedPixelHeight;

        // Animated GIFs (and multi-frame animated WebP) use WinUI BitmapImage with DecodePixelWidth/Height
        // capped to window bounds so animation works without decoding full-res frames into RAM.
        if ((ext.Equals(".gif", StringComparison.OrdinalIgnoreCase) || ext.Equals(".webp", StringComparison.OrdinalIgnoreCase))
            && decoder.FrameCount > 1)
        {
            var (targetW, targetH) = ComputeCappedDimensions(naturalW, naturalH, maxPixelWidth, maxPixelHeight);
            return new ImageDecodeResult(
                NaturalWidth: naturalW,
                NaturalHeight: naturalH,
                DecodedWidth: targetW,
                DecodedHeight: targetH,
                BgraPixels: null,
                UseAnimatedBitmapImage: true,
                DecoderName: "WIC (Animated)");
        }

        // Note: BitmapTransform ScaledWidth/ScaledHeight apply BEFORE EXIF orientation rotation in WIC.
        int rawW = (int)decoder.PixelWidth;
        int rawH = (int)decoder.PixelHeight;
        bool swapsAxes = naturalW != rawW && naturalW == rawH;

        int boundRawW = swapsAxes ? maxPixelHeight : maxPixelWidth;
        int boundRawH = swapsAxes ? maxPixelWidth : maxPixelHeight;
        var (scaledRawW, scaledRawH) = ComputeCappedDimensions(rawW, rawH, boundRawW, boundRawH);

        var transform = new BitmapTransform
        {
            ScaledWidth = (uint)scaledRawW,
            ScaledHeight = (uint)scaledRawH,
            InterpolationMode = BitmapInterpolationMode.Fant,
        };

        var pixelData = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            transform,
            ExifOrientationMode.RespectExifOrientation,
            ColorManagementMode.ColorManageToSRgb).AsTask(ct).ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();
        byte[] bgra = pixelData.DetachPixelData();

        int decodedW = swapsAxes ? scaledRawH : scaledRawW;
        int decodedH = swapsAxes ? scaledRawW : scaledRawH;

        return new ImageDecodeResult(
            NaturalWidth: naturalW,
            NaturalHeight: naturalH,
            DecodedWidth: decodedW,
            DecodedHeight: decodedH,
            BgraPixels: bgra,
            UseAnimatedBitmapImage: false,
            DecoderName: "WIC");
    }

    private static int s_magickLimitsConfigured;

    private static ImageDecodeResult DecodeWithMagick(
        string filePath,
        int maxPixelWidth,
        int maxPixelHeight,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // Cap Magick.NET memory & CPU threads strictly once on first lazy fallback load.
        if (Interlocked.Exchange(ref s_magickLimitsConfigured, 1) == 0)
        {
            ResourceLimits.Memory = 128UL * 1024 * 1024;
            ResourceLimits.Thread = (ulong)Math.Max(1, Environment.ProcessorCount / 2);
        }

        // MagickImage is instantiated strictly on demand and disposed immediately when leaving this method.
        var settings = new MagickReadSettings
        {
            FrameIndex = 0,
            FrameCount = 1,
        };

        using var image = new MagickImage(filePath, settings);
        ct.ThrowIfCancellationRequested();

        image.AutoOrient();

        int naturalW = (int)image.Width;
        int naturalH = (int)image.Height;
        var (targetW, targetH) = ComputeCappedDimensions(naturalW, naturalH, maxPixelWidth, maxPixelHeight);

        if (targetW < naturalW || targetH < naturalH)
        {
            var geo = new MagickGeometry((uint)targetW, (uint)targetH) { IgnoreAspectRatio = false };
            image.Resize(geo);
        }

        ct.ThrowIfCancellationRequested();

        image.ColorSpace = ColorSpace.sRGB;
        int outW = (int)image.Width;
        int outH = (int)image.Height;

        using var pixels = image.GetPixelsUnsafe();
        byte[]? bgra = pixels.ToByteArray(PixelMapping.BGRA);
        if (bgra is null)
        {
            throw new InvalidOperationException("Failed to extract pixel buffer from Magick.NET.");
        }

        // Premultiply alpha for WinUI WriteableBitmap.
        for (int i = 0; i < bgra.Length; i += 4)
        {
            byte a = bgra[i + 3];
            if (a < 255)
            {
                bgra[i] = (byte)((bgra[i] * a) / 255);
                bgra[i + 1] = (byte)((bgra[i + 1] * a) / 255);
                bgra[i + 2] = (byte)((bgra[i + 2] * a) / 255);
            }
        }

        return new ImageDecodeResult(
            NaturalWidth: naturalW,
            NaturalHeight: naturalH,
            DecodedWidth: outW,
            DecodedHeight: outH,
            BgraPixels: bgra,
            UseAnimatedBitmapImage: false,
            DecoderName: "Magick.NET");
    }

    public static (int Width, int Height) ComputeCappedDimensions(int naturalW, int naturalH, int maxW, int maxH)
    {
        if (naturalW <= 0 || naturalH <= 0) return (maxW, maxH);
        if (naturalW <= maxW && naturalH <= maxH) return (naturalW, naturalH);

        double scale = Math.Min((double)maxW / naturalW, (double)maxH / naturalH);
        int w = Math.Max(1, (int)Math.Round(naturalW * scale));
        int h = Math.Max(1, (int)Math.Round(naturalH * scale));
        return (w, h);
    }
}
