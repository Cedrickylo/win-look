using Windows.Graphics.Imaging;
using Windows.Storage;
using WinLook.Models;

namespace WinLook.Previewers;

/// <summary>
/// Decodes images capped strictly to viewport pixel bounds via native Windows Imaging Component (WIC)
/// so large photos and camera RAWs never decode full raw buffers into RAM.
/// Zero third-party native image libraries shipped.
/// </summary>
public static class ImagePreviewDecoder
{
    public static async Task<ImageDecodeResult> DecodeAsync(
        string filePath,
        int maxPixelWidth,
        int maxPixelHeight,
        CancellationToken ct,
        bool lowPower = false)
    {
        ct.ThrowIfCancellationRequested();
        maxPixelWidth = Math.Max(64, maxPixelWidth);
        maxPixelHeight = Math.Max(64, maxPixelHeight);

        string ext = Path.GetExtension(filePath);
        return await DecodeWithWicAsync(filePath, ext, maxPixelWidth, maxPixelHeight, lowPower, ct).ConfigureAwait(false);
    }

    private static async Task<ImageDecodeResult> DecodeWithWicAsync(
        string filePath,
        string ext,
        int maxPixelWidth,
        int maxPixelHeight,
        bool lowPower,
        CancellationToken ct)
    {
        var storageFile = await StorageFile.GetFileFromPathAsync(filePath).AsTask(ct).ConfigureAwait(false);
        using var stream = await storageFile.OpenReadAsync().AsTask(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        int naturalW = (int)decoder.OrientedPixelWidth;
        int naturalH = (int)decoder.OrientedPixelHeight;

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
            InterpolationMode = lowPower ? BitmapInterpolationMode.Linear : BitmapInterpolationMode.Fant,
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
