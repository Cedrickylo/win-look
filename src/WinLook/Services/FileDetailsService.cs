using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using Microsoft.UI.Xaml.Media.Imaging;
using WinLook.Interop;
using WinLook.Models;

namespace WinLook.Services;

public static class FileDetailsService
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".heic", ".heif", ".avif", ".gif", ".bmp",
        ".tif", ".tiff", ".ico", ".dng", ".cr2", ".nef", ".arw", ".rw2", ".psd", ".xcf"
    };

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".mov", ".avi", ".webm", ".wmv", ".flv", ".m4v", ".ts", ".3gp"
    };

    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".wav", ".flac", ".m4a", ".aac", ".ogg", ".opus", ".wma", ".alac", ".aiff"
    };

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".csv", ".tsv", ".log", ".ini", ".cfg", ".env", ".xml", ".yaml", ".yml",
        ".json", ".toml", ".html", ".htm", ".css", ".js", ".mjs", ".cjs", ".ts", ".tsx", ".jsx",
        ".cs", ".java", ".py", ".cpp", ".cc", ".cxx", ".c", ".h", ".hpp", ".sql", ".sh", ".bat",
        ".cmd", ".ps1", ".psm1", ".psd1", ".csproj", ".sln", ".slnx", ".props", ".targets",
        ".xaml", ".config", ".gitignore", ".gitattributes", ".editorconfig"
    };

    private static readonly HashSet<string> OfficeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".docx", ".doc", ".docm",
        ".xlsx", ".xls", ".xlsm", ".xlsb",
        ".pptx", ".ppt", ".pptm", ".ppsx"
    };

    private static readonly HashSet<string> ArchiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".7z", ".rar", ".tar", ".gz", ".tgz", ".bz2", ".xz", ".iso"
    };

    private static readonly HashSet<string> FontExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ttf", ".otf", ".woff", ".woff2"
    };

    public static PreviewKind ClassifyPath(string path)
    {
        if (Directory.Exists(path))
        {
            return PreviewKind.Folder;
        }

        string ext = Path.GetExtension(path);
        if (string.IsNullOrEmpty(ext))
        {
            string name = Path.GetFileName(path);
            if (name.Equals("Dockerfile", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Makefile", StringComparison.OrdinalIgnoreCase)
                || name.Equals("LICENSE", StringComparison.OrdinalIgnoreCase)
                || name.Equals("README", StringComparison.OrdinalIgnoreCase))
            {
                return PreviewKind.Text;
            }
            return PreviewKind.Summary;
        }

        if (ext.Equals(".svg", StringComparison.OrdinalIgnoreCase)) return PreviewKind.Svg;
        if (ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase)) return PreviewKind.Pdf;
        if (ImageExtensions.Contains(ext)) return PreviewKind.Image;
        if (VideoExtensions.Contains(ext)) return PreviewKind.Video;
        if (AudioExtensions.Contains(ext)) return PreviewKind.Audio;
        if (TextExtensions.Contains(ext)) return PreviewKind.Text;
        if (OfficeExtensions.Contains(ext)) return PreviewKind.Office;
        if (ArchiveExtensions.Contains(ext)) return PreviewKind.Archive;
        if (FontExtensions.Contains(ext)) return PreviewKind.Font;

        return PreviewKind.Summary;
    }

    public static FileDetailsInfo GetFileDetails(string path)
    {
        bool isDir = Directory.Exists(path);
        string typeName = GetShellTypeName(path, isDir);

        if (isDir)
        {
            var di = new DirectoryInfo(path);
            int itemCount = 0;
            try
            {
                itemCount = Directory.EnumerateFileSystemEntries(path).Take(1_001).Count();
            }
            catch
            {
                // Access denied or transient error.
            }

            string countLabel = itemCount > 1_000 ? "1,000+ items" : $"{itemCount:N0} {(itemCount == 1 ? "item" : "items")}";
            return new FileDetailsInfo(
                FilePath: path,
                FileName: string.IsNullOrEmpty(di.Name) ? path : di.Name,
                FileType: string.IsNullOrEmpty(typeName) ? "File folder" : typeName,
                SizeBytes: 0,
                FormattedSize: countLabel,
                CreatedAt: di.CreationTimeUtc,
                ModifiedAt: di.LastWriteTimeUtc,
                AccessedAt: di.LastAccessTimeUtc,
                Attributes: di.Attributes,
                IsDirectory: true);
        }

        var fi = new FileInfo(path);
        long size = fi.Exists ? fi.Length : 0;
        return new FileDetailsInfo(
            FilePath: path,
            FileName: fi.Name,
            FileType: string.IsNullOrEmpty(typeName) ? $"{fi.Extension.TrimStart('.').ToUpperInvariant()} File" : typeName,
            SizeBytes: size,
            FormattedSize: ArchiveEntryInfo.FormatByteSize(size),
            CreatedAt: fi.Exists ? fi.CreationTimeUtc : DateTimeOffset.MinValue,
            ModifiedAt: fi.Exists ? fi.LastWriteTimeUtc : DateTimeOffset.MinValue,
            AccessedAt: fi.Exists ? fi.LastAccessTimeUtc : DateTimeOffset.MinValue,
            Attributes: fi.Exists ? fi.Attributes : FileAttributes.Normal,
            IsDirectory: false);
    }

    public static string GetShellTypeName(string path, bool isDirectory)
    {
        var shfi = new NativeMethods.SHFILEINFOW();
        uint attrs = isDirectory ? NativeMethods.FILE_ATTRIBUTE_DIRECTORY : NativeMethods.FILE_ATTRIBUTE_NORMAL;
        uint flags = NativeMethods.SHGFI_TYPENAME | NativeMethods.SHGFI_USEFILEATTRIBUTES;

        NativeMethods.SHGetFileInfoW(path, attrs, ref shfi, (uint)Marshal.SizeOf<NativeMethods.SHFILEINFOW>(), flags);
        return shfi.szTypeName ?? string.Empty;
    }

    /// <summary>
    /// Extracts the native Windows Shell file icon into raw top-down BGRA32 pixels on any thread.
    /// Immediately destroys all Win32 HICON/HBITMAP handles.
    /// </summary>
    public static unsafe (byte[] Pixels, int Width, int Height)? ExtractShellIconBgra(string path, bool isDirectory, bool largeIcon)
    {
        var shfi = new NativeMethods.SHFILEINFOW();
        uint attrs = isDirectory ? NativeMethods.FILE_ATTRIBUTE_DIRECTORY : NativeMethods.FILE_ATTRIBUTE_NORMAL;
        uint flags = NativeMethods.SHGFI_ICON | (largeIcon ? NativeMethods.SHGFI_LARGEICON : NativeMethods.SHGFI_SMALLICON);

        nint res = NativeMethods.SHGetFileInfoW(path, attrs, ref shfi, (uint)Marshal.SizeOf<NativeMethods.SHFILEINFOW>(), flags);
        if (res == 0 || shfi.hIcon == 0)
        {
            flags |= NativeMethods.SHGFI_USEFILEATTRIBUTES;
            res = NativeMethods.SHGetFileInfoW(path, attrs, ref shfi, (uint)Marshal.SizeOf<NativeMethods.SHFILEINFOW>(), flags);
            if (res == 0 || shfi.hIcon == 0) return null;
        }

        try
        {
            if (!NativeMethods.GetIconInfo(shfi.hIcon, out var iconInfo))
            {
                return null;
            }

            try
            {
                nint hbm = iconInfo.hbmColor != 0 ? iconInfo.hbmColor : iconInfo.hbmMask;
                if (hbm == 0) return null;

                if (NativeMethods.GetObjectW(hbm, Marshal.SizeOf<NativeMethods.BITMAP>(), out var bmp) == 0)
                {
                    return null;
                }

                int width = bmp.bmWidth;
                int height = iconInfo.hbmColor != 0 ? bmp.bmHeight : bmp.bmHeight / 2;
                if (width <= 0 || height <= 0) return null;

                var pixels = new byte[width * height * 4];
                var bmi = new NativeMethods.BITMAPINFO
                {
                    bmiHeader = new NativeMethods.BITMAPINFOHEADER
                    {
                        biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
                        biWidth = width,
                        biHeight = -height, // top-down
                        biPlanes = 1,
                        biBitCount = 32,
                        biCompression = NativeMethods.BI_RGB,
                    }
                };

                nint hdc = NativeMethods.CreateCompatibleDC(0);
                if (hdc == 0) return null;
                try
                {
                    fixed (byte* pPixels = pixels)
                    {
                        int rows = NativeMethods.GetDIBits(hdc, hbm, 0, (uint)height, pPixels, ref bmi, NativeMethods.DIB_RGB_COLORS);
                        if (rows == 0) return null;
                    }

                    // Ensure icons without alpha channel still render visibly by fixing 0-alpha opaque pixels.
                    bool hasAnyAlpha = false;
                    for (int i = 3; i < pixels.Length; i += 4)
                    {
                        if (pixels[i] != 0)
                        {
                            hasAnyAlpha = true;
                            break;
                        }
                    }
                    if (!hasAnyAlpha)
                    {
                        for (int i = 0; i < pixels.Length; i += 4)
                        {
                            if (pixels[i] != 0 || pixels[i + 1] != 0 || pixels[i + 2] != 0)
                            {
                                pixels[i + 3] = 255;
                            }
                        }
                    }

                    return (pixels, width, height);
                }
                finally
                {
                    NativeMethods.DeleteDC(hdc);
                }
            }
            finally
            {
                if (iconInfo.hbmColor != 0) NativeMethods.DeleteObject(iconInfo.hbmColor);
                if (iconInfo.hbmMask != 0) NativeMethods.DeleteObject(iconInfo.hbmMask);
            }
        }
        finally
        {
            NativeMethods.DestroyIcon(shfi.hIcon);
        }
    }

    public static WriteableBitmap CreateWriteableBitmapFromBgra(byte[] pixels, int width, int height)
    {
        var wb = new WriteableBitmap(width, height);
        using var stream = wb.PixelBuffer.AsStream();
        stream.Write(pixels, 0, pixels.Length);
        wb.Invalidate();
        return wb;
    }

    public static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct)
    {
        await using var fs = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 65536,
            useAsync: true);

        byte[] hash = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }
}
