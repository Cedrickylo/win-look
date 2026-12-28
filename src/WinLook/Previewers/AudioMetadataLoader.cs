using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage;
using Windows.Storage.FileProperties;
using WinLook.Models;

namespace WinLook.Previewers;

/// <summary>
/// Reads audio metadata and embedded album art via native Windows StorageFile properties
/// (zero third-party audio tag parser overhead).
/// </summary>
public static class AudioMetadataLoader
{
    public static async Task<AudioMetadataInfo> LoadAsync(string filePath, CancellationToken ct)
    {
        var storageFile = await StorageFile.GetFileFromPathAsync(filePath).AsTask(ct);
        var music = await storageFile.Properties.GetMusicPropertiesAsync().AsTask(ct);
        ct.ThrowIfCancellationRequested();

        BitmapImage? albumArt = null;
        try
        {
            using var thumb = await storageFile.GetThumbnailAsync(ThumbnailMode.MusicView, 240, ThumbnailOptions.UseCurrentScale).AsTask(ct);
            if (thumb is not null && thumb.Type == ThumbnailType.Image && thumb.Size > 0)
            {
                ct.ThrowIfCancellationRequested();
                var bmp = new BitmapImage
                {
                    DecodePixelWidth = 240,
                    DecodePixelHeight = 240,
                };
                await bmp.SetSourceAsync(thumb).AsTask(ct);
                albumArt = bmp;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // No embedded album art; card displays clean Fluent music glyph.
        }

        string title = !string.IsNullOrWhiteSpace(music.Title)
            ? music.Title
            : Path.GetFileNameWithoutExtension(filePath);

        string artist = !string.IsNullOrWhiteSpace(music.Artist)
            ? music.Artist
            : !string.IsNullOrWhiteSpace(music.AlbumArtist)
                ? music.AlbumArtist
                : "Unknown Artist";

        return new AudioMetadataInfo(
            Title: title,
            Artist: artist,
            Album: music.Album ?? string.Empty,
            Year: music.Year,
            Duration: music.Duration,
            BitrateKbps: music.Bitrate / 1000,
            AlbumArt: albumArt);
    }
}
