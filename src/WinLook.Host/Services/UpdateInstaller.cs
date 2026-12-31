using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using WinLook.Logging;
using WinLook.Models;

namespace WinLook.Host.Services;

/// <summary>
/// Downloads, cryptographically verifies (SHA-256), and applies WinLook updates
/// for both Inno Setup per-user/all-users installations and Portable ZIP builds.
/// </summary>
public sealed class UpdateInstaller
{
    private const string InnoUninstallKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{7C1B6F52-3D2A-4E8B-9A41-5B0E6D3F8A21}_is1";
    private const int DownloadBufferSize = 81920;

    private static readonly string UpdatesDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WinLook",
        "Updates");

    public static bool IsPortableInstallation()
    {
        try
        {
            string baseDir = NormalizeDirectoryPath(AppContext.BaseDirectory);
            if (File.Exists(Path.Combine(baseDir, "unins000.exe")))
            {
                return false;
            }

            if (MatchesInnoInstallLocation(Registry.CurrentUser, baseDir)
                || MatchesInnoInstallLocation(Registry.LocalMachine, baseDir))
            {
                return false;
            }
        }
        catch
        {
            // Fall through to portable assumption if registry/filesystem check fails.
        }

        return true;
    }

    public static void CleanupStaleUpdates()
    {
        try
        {
            if (!Directory.Exists(UpdatesDirectory)) return;

            foreach (string file in Directory.EnumerateFiles(UpdatesDirectory))
            {
                try { File.Delete(file); } catch { }
            }

            foreach (string dir in Directory.EnumerateDirectories(UpdatesDirectory))
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        }
        catch
        {
            // Best-effort cleanup only.
        }
    }

    public async Task<(bool Launched, string? ErrorMessage)> DownloadAndInstallAsync(
        UpdateReleaseInfo release,
        string userAgent,
        Action<UpdateProgressInfo> reportProgress,
        Action requestHostExit,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(release.AssetDownloadUrl) || string.IsNullOrWhiteSpace(release.AssetName))
        {
            return (false, "No compatible update package was found for this system architecture.");
        }

        if (!IsTrustedDownloadUri(release.AssetDownloadUrl))
        {
            return (false, "Refused to download update from an untrusted URL.");
        }

        if (release.IsPortableMode && !IsDirectoryWritable(AppContext.BaseDirectory))
        {
            return (false, "WinLook's folder is read-only. Move the portable folder to a writable location or update manually from GitHub.");
        }

        Directory.CreateDirectory(UpdatesDirectory);

        string safeAssetName = Path.GetFileName(release.AssetName);
        string partialPath = Path.Combine(UpdatesDirectory, safeAssetName + ".partial");
        string finalPath = Path.Combine(UpdatesDirectory, safeAssetName);

        try
        {
            using var http = CreateHttpClient(userAgent);

            reportProgress(new UpdateProgressInfo(
                UpdateCheckState.Downloading,
                0,
                0,
                release.AssetSizeBytes,
                $"Downloading {safeAssetName}..."));

            await DownloadFileWithProgressAsync(http, release.AssetDownloadUrl, partialPath, release.AssetSizeBytes, reportProgress, ct)
                .ConfigureAwait(false);

            // Verify SHA-256 against SHA256SUMS.txt when available on the GitHub Release.
            if (!string.IsNullOrWhiteSpace(release.ChecksumsDownloadUrl) && IsTrustedDownloadUri(release.ChecksumsDownloadUrl))
            {
                reportProgress(new UpdateProgressInfo(
                    UpdateCheckState.Verifying,
                    100,
                    release.AssetSizeBytes,
                    release.AssetSizeBytes,
                    "Verifying SHA-256 checksum..."));

                var (verified, verifyError) = await VerifySha256Async(http, release.ChecksumsDownloadUrl, safeAssetName, partialPath, ct)
                    .ConfigureAwait(false);

                if (!verified)
                {
                    TryDeleteFile(partialPath);
                    return (false, verifyError ?? "SHA-256 verification failed.");
                }
            }

            ct.ThrowIfCancellationRequested();
            File.Move(partialPath, finalPath, overwrite: true);

            reportProgress(new UpdateProgressInfo(
                UpdateCheckState.Installing,
                100,
                release.AssetSizeBytes,
                release.AssetSizeBytes,
                "Installing update and restarting WinLook..."));

            if (release.IsPortableMode)
            {
                return ApplyPortableUpdate(finalPath, release.LatestVersion, requestHostExit);
            }

            return ApplyInstallerUpdate(finalPath, requestHostExit);
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(partialPath);
            throw;
        }
        catch (Exception ex)
        {
            TryDeleteFile(partialPath);
            CrashLogger.Log("UpdateInstaller.DownloadAndInstall", ex);
            return (false, $"Update failed: {ex.Message}");
        }
    }

    private static async Task DownloadFileWithProgressAsync(
        HttpClient http,
        string url,
        string destinationPath,
        long expectedSize,
        Action<UpdateProgressInfo> reportProgress,
        CancellationToken ct)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        long totalBytes = response.Content.Headers.ContentLength ?? expectedSize;
        await using var sourceStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var destStream = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, DownloadBufferSize, useAsync: true);

        byte[] buffer = new byte[DownloadBufferSize];
        long totalRead = 0;
        long lastReportTick = Environment.TickCount64;

        while (true)
        {
            int bytesRead = await sourceStream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
            if (bytesRead == 0) break;

            await destStream.WriteAsync(buffer.AsMemory(0, bytesRead), ct).ConfigureAwait(false);
            totalRead += bytesRead;

            long now = Environment.TickCount64;
            if (now - lastReportTick >= 100)
            {
                lastReportTick = now;
                double pct = totalBytes > 0 ? Math.Clamp((double)totalRead * 100.0 / totalBytes, 0, 100) : 0;
                reportProgress(new UpdateProgressInfo(
                    UpdateCheckState.Downloading,
                    pct,
                    totalRead,
                    totalBytes,
                    $"Downloading... {FormatBytes(totalRead)} / {(totalBytes > 0 ? FormatBytes(totalBytes) : "?")}"));
            }
        }

        await destStream.FlushAsync(ct).ConfigureAwait(false);
        reportProgress(new UpdateProgressInfo(
            UpdateCheckState.Downloading,
            100,
            totalRead,
            totalBytes > 0 ? totalBytes : totalRead,
            $"Downloaded {FormatBytes(totalRead)}"));
    }

    private static async Task<(bool Verified, string? Error)> VerifySha256Async(
        HttpClient http,
        string checksumsUrl,
        string targetFileName,
        string downloadedFilePath,
        CancellationToken ct)
    {
        string checksumsText = await http.GetStringAsync(checksumsUrl, ct).ConfigureAwait(false);
        string? expectedHex = null;

        foreach (string rawLine in checksumsText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (line.Length < 65) continue;

            int sepIdx = line.IndexOfAny([' ', '\t']);
            if (sepIdx != 64) continue;

            string hashPart = line[..64].Trim();
            string namePart = line[sepIdx..].Trim().TrimStart('*');
            if (namePart.Equals(targetFileName, StringComparison.OrdinalIgnoreCase))
            {
                expectedHex = hashPart;
                break;
            }
        }

        if (string.IsNullOrEmpty(expectedHex))
        {
            return (false, $"Could not find SHA-256 entry for {targetFileName} in SHA256SUMS.txt.");
        }

        byte[] expectedBytes;
        try
        {
            expectedBytes = Convert.FromHexString(expectedHex);
        }
        catch
        {
            return (false, "SHA256SUMS.txt contained an invalid hash format.");
        }

        await using var fileStream = new FileStream(downloadedFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, DownloadBufferSize, useAsync: true);
        byte[] actualBytes = await SHA256.HashDataAsync(fileStream, ct).ConfigureAwait(false);

        if (!CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes))
        {
            return (false, "Downloaded file failed SHA-256 integrity verification. The download may be corrupted.");
        }

        return (true, null);
    }

    private static (bool Launched, string? ErrorMessage) ApplyInstallerUpdate(string installerPath, Action requestHostExit)
    {
        string installDir = NormalizeDirectoryPath(AppContext.BaseDirectory);
        bool writable = IsDirectoryWritable(installDir);
        string logPath = Path.Combine(UpdatesDirectory, "install.log");

        bool isProgramFilesInstall = installDir.StartsWith(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            StringComparison.OrdinalIgnoreCase);
        string scopeFlag = isProgramFilesInstall && !writable ? "/ALLUSERS" : "/CURRENTUSER";

        string arguments = writable
            ? $"/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /FORCECLOSEAPPLICATIONS /SP- {scopeFlag} /AUTOUPDATE=1 /DIR=\"{installDir}\" /LOG=\"{logPath}\""
            : $"/SILENT /NORESTART /CLOSEAPPLICATIONS /FORCECLOSEAPPLICATIONS /SP- {scopeFlag} /AUTOUPDATE=1 /DIR=\"{installDir}\" /LOG=\"{logPath}\"";

        var psi = new ProcessStartInfo
        {
            FileName = installerPath,
            Arguments = arguments,
            UseShellExecute = !writable,
            WorkingDirectory = UpdatesDirectory,
        };

        var proc = Process.Start(psi);
        if (proc is null)
        {
            return (false, "Failed to start the WinLook installer.");
        }

        requestHostExit();
        return (true, null);
    }

    private static (bool Launched, string? ErrorMessage) ApplyPortableUpdate(string zipPath, string version, Action requestHostExit)
    {
        string stageDir = Path.Combine(UpdatesDirectory, $"stage-{SanitizePathSegment(version)}");
        if (Directory.Exists(stageDir))
        {
            Directory.Delete(stageDir, recursive: true);
        }
        Directory.CreateDirectory(stageDir);

        string stageRoot = Path.GetFullPath(stageDir) + Path.DirectorySeparatorChar;
        using (var archive = ZipFile.OpenRead(zipPath))
        {
            foreach (var entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name))
                {
                    continue;
                }

                string destPath = Path.GetFullPath(Path.Combine(stageDir, entry.FullName));
                if (!destPath.StartsWith(stageRoot, StringComparison.OrdinalIgnoreCase))
                {
                    Directory.Delete(stageDir, recursive: true);
                    return (false, "Portable archive contained an unsafe file path.");
                }

                string? parent = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(parent))
                {
                    Directory.CreateDirectory(parent);
                }

                entry.ExtractToFile(destPath, overwrite: true);
            }
        }

        if (!File.Exists(Path.Combine(stageDir, "WinLook.exe"))
            || !File.Exists(Path.Combine(stageDir, "WinLook.Preview.exe")))
        {
            Directory.Delete(stageDir, recursive: true);
            return (false, "Portable archive is missing required WinLook binaries.");
        }

        string targetDir = NormalizeDirectoryPath(AppContext.BaseDirectory);
        string scriptPath = Path.Combine(UpdatesDirectory, "apply-portable-update.cmd");
        int hostPid = Environment.ProcessId;

        string script = $"""
@echo off
setlocal
set "HOST_PID={hostPid}"
set "STAGE_DIR={stageDir}"
set "TARGET_DIR={targetDir}"
set "ZIP_FILE={zipPath}"

set /a ATTEMPTS=0
:waitloop
tasklist /FI "PID eq %HOST_PID%" 2>nul | find "%HOST_PID%" >nul
if not errorlevel 1 (
    set /a ATTEMPTS+=1
    if %ATTEMPTS% GEQ 40 goto forcekill
    ping -n 1 -w 500 127.0.0.1 >nul
    goto waitloop
)
goto apply

:forcekill
taskkill /F /T /IM WinLook.Preview.exe >nul 2>&1
taskkill /F /PID %HOST_PID% >nul 2>&1
ping -n 1 -w 500 127.0.0.1 >nul

:apply
robocopy "%STAGE_DIR%" "%TARGET_DIR%" /E /R:6 /W:1 /NFL /NDL /NJH /NJS /NC /NS /NP >nul
start "" "%TARGET_DIR%\WinLook.exe"
rmdir /S /Q "%STAGE_DIR%" >nul 2>&1
del /F /Q "%ZIP_FILE%" >nul 2>&1
del /F /Q "%~f0" >nul 2>&1
""";

        File.WriteAllText(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c \"\"{scriptPath}\"\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = UpdatesDirectory,
        };

        var proc = Process.Start(psi);
        if (proc is null)
        {
            return (false, "Failed to launch portable updater helper.");
        }

        requestHostExit();
        return (true, null);
    }

    private static HttpClient CreateHttpClient(string userAgent)
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            AutomaticDecompression = System.Net.DecompressionMethods.All,
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMinutes(10),
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
        return client;
    }

    private static bool IsTrustedDownloadUri(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (!uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;

        string host = uri.Host;
        return host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase)
            || host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchesInnoInstallLocation(RegistryKey root, string normalizedBaseDir)
    {
        using var key = root.OpenSubKey(InnoUninstallKeyPath, writable: false);
        if (key?.GetValue("InstallLocation") is string installLoc && !string.IsNullOrWhiteSpace(installLoc))
        {
            return NormalizeDirectoryPath(installLoc).Equals(normalizedBaseDir, StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    private static string NormalizeDirectoryPath(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static bool IsDirectoryWritable(string dir)
    {
        try
        {
            string probe = Path.Combine(dir, $".winlook-write-probe-{Guid.NewGuid():N}.tmp");
            using (File.Create(probe, 1, FileOptions.DeleteOnClose)) { }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string SanitizePathSegment(string input)
    {
        var sb = new StringBuilder(input.Length);
        foreach (char c in input)
        {
            sb.Append(char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_');
        }
        return sb.Length > 0 ? sb.ToString() : "latest";
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // Ignore cleanup failure.
        }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:0.0} KB";
        return $"{kb / 1024.0:0.0} MB";
    }
}
