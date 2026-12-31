<div align="center">
  <img src="assets/logo.png" alt="WinLook logo" width="96" height="96" />
  <h1>WinLook</h1>
  <p>
    A lightweight, native <strong>Windows 11</strong> utility combining instant <strong>Spacebar Quick Preview</strong> for File Explorer &amp; Desktop with a crash-isolated <strong>Keep Awake</strong> system tray host — built with <strong>WinUI 3</strong>, <strong>Mica</strong>, <strong>EcoQoS</strong>, and zero Explorer shell extensions.
  </p>

  <p>
    <a href="https://github.com/Cedrickylo/win-look/releases/latest">
      <img src="https://img.shields.io/github/v/release/Cedrickylo/win-look?style=flat-square&amp;label=Release&amp;color=0078D4" alt="Latest Release" />
    </a>
    <img src="https://img.shields.io/badge/Windows-11%20(x64%20%7C%20ARM64)-0078D4?style=flat-square&amp;logo=windows11&amp;logoColor=white" alt="Windows 11 x64 / ARM64" />
    <img src="https://img.shields.io/badge/.NET-11.0%20WinUI%203-512BD4?style=flat-square&amp;logo=dotnet&amp;logoColor=white" alt=".NET 11 WinUI 3" />
    <img src="https://img.shields.io/badge/Power-EcoQoS%20%2B%20Energy%20Saver-10893E?style=flat-square" alt="EcoQoS and Energy Saver" />
    <a href="LICENSE">
      <img src="https://img.shields.io/github/license/Cedrickylo/win-look?style=flat-square&amp;color=333333" alt="MIT License" />
    </a>
  </p>

  <p>
    <a href="#preview-gallery">Screenshots</a> •
    <a href="#features">Features</a> •
    <a href="#supported-formats">Supported Formats</a> •
    <a href="#architecture">Architecture</a> •
    <a href="#installation">Installation</a> •
    <a href="#building-from-source">Build from Source</a> •
    <a href="#troubleshooting">Troubleshooting</a>
  </p>
</div>

---

## Preview Gallery

<div align="center">
  <img src="assets/preview-image.png" alt="WinLook Image Quick Preview in Windows 11 Dark Mode with Mica chrome" width="880" />
  <p><em>Instant Spacebar Quick Preview with native Windows 11 Mica chrome, auto-sizing viewport, and Explorer-style details bar.</em></p>
</div>

<table>
  <tr>
    <td width="50%" align="center">
      <img src="assets/preview-code.png" alt="WinLook Source Code and Text Quick Preview" />
      <br />
      <strong>Streaming Code &amp; Text Preview</strong><br />
      <sub>256 KB instant cap with UTF-8/BOM detection and on-demand full load</sub>
    </td>
    <td width="50%" align="center">
      <img src="assets/preview-spreadsheet.png" alt="WinLook Virtualized Excel Spreadsheet Quick Preview" />
      <br />
      <strong>Virtualized Excel Grid</strong><br />
      <sub>Multi-sheet tabs, Light/Dark sheet toggle, and optional Native Excel view</sub>
    </td>
  </tr>
  <tr>
    <td colspan="2" align="center">
      <img src="assets/preview-archive.png" alt="WinLook Header-Only Archive Quick Preview" width="660" />
      <br />
      <strong>Header-Only Archive &amp; ISO Inspector</strong><br />
      <sub>Zero extraction to disk or RAM across ZIP, 7z, RAR, TAR, GZ, BZ2, XZ, and ISO</sub>
    </td>
  </tr>
</table>

---

## Features

### Instant Spacebar Quick Preview
- **Native File Explorer & Desktop Integration:** Press **`Space`** on any selected item in Windows 11 File Explorer (including multi-tabbed windows) or on the Desktop to open a preview immediately—without injecting shell extensions into `explorer.exe`.
- **Smart Input Awareness:** Ignores inline file renaming, search boxes, address bars, and modifier shortcuts so Spacebar never interferes with typing.
- **Debounced Arrow-Key Scrubbing:** Press **`←` `→` `↑` `↓`** while the preview is open to hot-swap through files continuously (~50 ms debounce, 110 ms in Energy Saver) with 2D spatial navigation for icon/tile views and Desktop layouts.
- **Native Windows 11 Fluent Chrome:** True Windows 11 **Mica** backdrop with flicker-free solid fallback transitions, automatic Dark/Light theme and accent sync, per-monitor DPI scaling, optional **Auto-Resize to Content**, Virtual Desktop pinning, and quick actions (**Open with**, **Open in default app**, **Windows Share**, **Pin on top**, **Close**).

### Built-In Keep Awake (Crash-Isolated)
- **Reliable Sleep & Display Prevention:** Uses native Win32 `SetThreadExecutionState` directly inside the lightweight host process (`WinLook.exe`), so even if a malformed file crashes the preview worker, Keep Awake stays uninterrupted.
- **Flexible Modes & Presets:** Choose **Off**, **Keep System Awake**, or **Keep Display Awake**, paired with **Indefinite**, **30 minutes**, **1 hour**, or **2 hours** one-shot timers (zero polling).
- **Theme-Aware Dynamic System Tray:** Pure Win32 `Shell_NotifyIconW` tray icon and native Windows 11 Dark/Light context menu that automatically adapts to taskbar theme changes and shows live Keep Awake status via an accent indicator dot and tooltip countdown.

### Built-In GitHub Releases Auto-Updater
- **Zero-Hang Background Checks & Offline Guard:** Periodically checks GitHub Releases (`Cedrickylo/win-look`) in the background using a zero-polling one-shot timer and `ETag` caching, automatically skipping checks when offline without errors.
- **Flexible Cadence & Silent Windows 11 Notifications:** Configure automatic checks to run **Off**, every **1 / 3 / 7 / 14 / 30 days**, or any **custom number of days (1–365)**, with silent-by-default native Windows 11 toast notifications (configurable to sound or tray-only).
- **Native WinUI 3 Release Notes & Hands-Free Update:** View formatted GitHub release notes inside a Mica-styled WinUI 3 window and click **Download & Update** to download, verify the **SHA-256** checksum against `SHA256SUMS.txt`, and automatically upgrade and relaunch either the per-user installer or portable edition.

### Ultra-Low-Resource & Battery-First Engineering
- **Permanent Efficiency Mode (EcoQoS):** The Win32 tray host runs continuously in Windows 11 EcoQoS (`~10 MB` idle RAM) with zero polling timers.
- **Idle Memory Trimming & Kernel Suspend:** The WinUI 3 preview worker drops into EcoQoS and trims its working set (`~17 MB` idle RAM) once previews close; toggling **Spacebar Quick Preview** off in the tray menu suspends the worker via `NtSuspendProcess` (`0%` CPU) for instant resume later.
- **Windows 11 24H2+ Energy Saver Integration:** Subscribes to `GUID_ENERGY_SAVER_STATUS` and legacy `GUID_POWER_SAVING_STATUS` via zero-polling Win32 power callbacks—automatically locking both processes to `IDLE_PRIORITY_CLASS` + EcoQoS, switching image scaling to linear interpolation, and throttling scrubbing cadence when Energy Saver is active.
- **Bounded, Read-Only Decoders:** Large photos and camera RAWs decode strictly at viewport bounds via native WIC; PDFs render a single page on demand via Direct2D (`Windows.Data.Pdf`); text files stream capped at 256 KB via `ArrayPool`; archives inspect headers only without extracting to disk.

---

## Supported Formats

| Category | Supported Extensions | Engine & Highlights |
| :--- | :--- | :--- |
| **Images & Camera RAW** | `.png`, `.jpg`, `.jpeg`, `.webp`, `.heic`, `.heif`, `.avif`, `.gif`, `.bmp`, `.tif`, `.tiff`, `.ico`, `.dng`, `.cr2`, `.nef`, `.arw`, `.rw2`, `.psd`, `.xcf` | Native Windows Imaging Component (WIC) capped to viewport bounds, EXIF orientation, sRGB color management, animated `.gif`/`.webp` playback |
| **Vector Graphics** | `.svg` | Native WinUI SVG image rendering with crisp scaling |
| **Video** | `.mp4`, `.mkv`, `.mov`, `.avi`, `.webm`, `.wmv`, `.flv`, `.m4v`, `.ts`, `.3gp` | Lazily instantiated native `MediaPlayerElement` with configurable auto-play |
| **Audio** | `.mp3`, `.wav`, `.flac`, `.m4a`, `.aac`, `.ogg`, `.opus`, `.wma`, `.alac`, `.aiff` | Compact Fluent card with native `StorageFile` metadata, duration, bitrate, and embedded album art |
| **PDF Documents** | `.pdf` | Native Direct2D `Windows.Data.Pdf` single-page renderer with `0.5×–3.0×` zoom and `Page Up` / `Page Down` |
| **Word Documents** | `.docx`, `.docm`, `.doc` | Native OpenXML paginated view with headings, tables, lazy embedded images, Light/Dark page toggle, and optional **Native Word** Shell `IPreviewHandler` |
| **Excel Spreadsheets** | `.xlsx`, `.xlsm`, `.xls`, `.xlsb` | UI-virtualized spreadsheet grid with sheet tabs, Light/Dark sheet toggle, and optional **Native Excel** Shell `IPreviewHandler` |
| **PowerPoint Decks** | `.pptx`, `.pptm`, `.ppsx`, `.ppt` | Visual slide deck with embedded media, mouse-wheel/touch-swipe/keyboard navigation, and optional Shell `IPreviewHandler` |
| **Text & Source Code** | `.txt`, `.md`, `.json`, `.yaml`, `.yml`, `.xml`, `.toml`, `.csv`, `.tsv`, `.log`, `.ini`, `.env`, `.html`, `.css`, `.js`, `.ts`, `.tsx`, `.jsx`, `.cs`, `.py`, `.java`, `.c`, `.cpp`, `.h`, `.sql`, `.ps1`, `.sh`, `.bat`, `.xaml`, `.csproj`, `.sln`, `.slnx`, `Dockerfile`, `Makefile`, `LICENSE`, `README` | Monospace (`Cascadia Mono` / `Consolas`) streaming reader capped at 256 KB with BOM/UTF-8 detection and **Load rest** button |
| **Archives & Disc Images** | `.zip`, `.7z`, `.rar`, `.tar`, `.gz`, `.tgz`, `.bz2`, `.xz`, `.iso` | Header-only Explorer-style Details ListView (`ZipArchive`, on-demand `SharpCompress`, built-in ISO 9660 / Joliet reader) |
| **Fonts** | `.ttf`, `.otf`, `.woff`, `.woff2` | Zero-dependency sfnt/WOFF header parser + live DirectWrite specimen preview |
| **Folders & Other Files** | Folders & any binary/unknown extension | Native shell icon summary card with item count/size, timestamps, attributes, and on-demand **SHA-256** hash computation |

---

## Keyboard Shortcuts & Tray Controls

### Preview Controls
| Input | Action |
| :--- | :--- |
| **`Space`** (in File Explorer or Desktop) | Open Quick Preview for the selected file or folder |
| **`Space`** or **`Esc`** (while preview is open) | Close Quick Preview |
| **`←` `→` `↑` `↓`** (while preview is open) | Navigate to adjacent files in Explorer / Desktop and hot-swap preview |
| **`Page Up` / `Page Down`** | Previous / next page (PDF & Word) or slide (PowerPoint) |
| **Mouse Wheel / Touch Swipe** (PowerPoint) | Switch slides smoothly |
| **Title Bar Drag** | Reposition preview window |

### System Tray Menu (Right-Click)
- **Spacebar Quick Preview** — Toggle global preview hook on/off (suspends worker kernel threads when off)
- **Keep Awake** — Switch between `Off`, `Keep System Awake`, and `Keep Display Awake`, plus duration presets (`Indefinite`, `30 minutes`, `1 hour`, `2 hours`)
- **Preview Options** — Toggle `Keep Preview Always on Top`, `Close When Focus Lost`, `Auto-Play Media`, and `Auto-Resize Window to Content`
- **Updates** — Check GitHub Releases manually, set automatic check intervals (`Off`, `1 / 3 / 7 / 14 / 30` days, or custom days), toggle silent Windows 11 update notifications, or view release notes and auto-update
- **Run on Startup** — Toggle per-user Windows sign-in startup (`HKCU\Software\Microsoft\Windows\CurrentVersion\Run`)
- **Exit** — Gracefully shuts down both the preview worker and tray host

---

## Architecture

WinLook separates system stability from rich media/document rendering using an isolated two-process model:

```mermaid
flowchart LR
    subgraph Host["WinLook.exe (Pure Win32 Host — Permanent EcoQoS)"]
        Tray["TrayIconService<br/>Native Win32 Dark/Light Menu"]
        Awake["KeepAwakeService<br/>SetThreadExecutionState"]
        Sup["WorkerSupervisor<br/>Job Object + Crash Breaker"]
        PowerH["EnergySaverMonitor<br/>Win32 Power Callbacks"]
    end

    subgraph IPC["Current-User Named Pipe IPC"]
        Pipe["Settings · Suspend/Resume<br/>Theme · Energy Saver · Shutdown"]
    end

    subgraph Worker["WinLook.Preview.exe (Isolated WinUI 3 Worker)"]
        Hook["KeyboardHookService<br/>WH_KEYBOARD_LL Fast Path"]
        Shell["ShellExplorerService<br/>IShellWindows / IFolderView"]
        Coord["PreviewCoordinator<br/>Debounced Hot-Swap"]
        Win["PreviewWindow<br/>Mica · DPI · Read-Only Previewers"]
    end

    Sup <--> Pipe
    Pipe <--> Coord
    Tray --> Awake
    Tray --> Sup
    PowerH --> Sup
    Hook --> Coord
    Shell --> Coord
    Coord --> Win
```

- **Crash Isolation & Self-Healing:** If a corrupted media or document file terminates `WinLook.Preview.exe`, `WorkerSupervisor` restarts it with exponential backoff (`250 ms → 1 s → 3 s → 10 s`) and trips a safety breaker after 5 crashes within 60 seconds—offering a one-click **Restart Quick Preview** tray item while Keep Awake remains unaffected.
- **Zero Orphaned Processes:** The worker is assigned to a Win32 Job Object (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`), guaranteeing immediate OS cleanup if the host ever exits unexpectedly.

---

## Installation

### Recommended: Windows Installer
1. Download the latest **`WinLook-Setup-*-x64.exe`** from [**GitHub Releases**](https://github.com/Cedrickylo/win-look/releases/latest).
2. Run the dark-mode installer—it installs per-user into `%LocalAppData%\Programs\WinLook` with **no UAC admin prompt** required.
3. Ensure your machine has the shared [.NET 11 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/11.0) and [Windows App Runtime 2.x](https://learn.microsoft.com/windows/apps/windows-app-sdk/downloads) installed (standard on modern Windows 11 systems).

### Clean Uninstall
Uninstall anytime from **Windows Settings → Apps → Installed apps → WinLook → Uninstall**. The installer gracefully terminates both processes and removes shortcuts and startup registry entries cleanly.

---

## Building from Source

### Prerequisites
- Windows 11 (`x64` or `ARM64`, build 22000+)
- [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) (`winget install Microsoft.DotNet.SDK.11`)
- [Windows App Runtime](https://learn.microsoft.com/windows/apps/windows-app-sdk/downloads)
- *(Optional, for packaging the installer)* [Inno Setup 6.6+](https://jrsoftware.org/isinfo.php) (`winget install JRSoftware.InnoSetup`)

### Build & Run
```powershell
# Clone the repository
git clone https://github.com/Cedrickylo/win-look.git
cd win-look

# Build Release (x64)
dotnet build WinLook.slnx -c Release -p:Platform=x64

# Publish combined host + worker output (and build installer if Inno Setup is installed)
.\installer\build.ps1

# Launch WinLook from the published folder
.\publish\x64\WinLook.exe
```

> [!NOTE]
> Unpackaged WinUI 3 apps require compiled `.xbf` and `.pri` resources alongside the published binaries. Using `.\installer\build.ps1` automatically stages both `WinLook.exe` and `WinLook.Preview.exe`, copies all required `.xbf`/`.pri` files, prunes unused locale and WebView2 artifacts, and compiles `dist\WinLook-Setup-1.0.0-x64.exe` when Inno Setup is available.

---

## Project Structure

```text
.
├── WinLook.slnx
├── bitbucket-pipelines.yml           # Automated Bitbucket → GitHub mirror workflow
├── .github/
│   ├── workflows/release.yml         # Automated GitHub Release build & publish workflow
│   ├── ISSUE_TEMPLATE/               # Bug report & feature request forms
│   └── PULL_REQUEST_TEMPLATE.md
├── assets/                           # App logo and privacy-safe README visuals
├── installer/
│   ├── WinLook.iss                   # Inno Setup 6.6+ dark-mode per-user installer
│   └── build.ps1                     # Staged publish, storage pruning & installer build script
└── src/
    ├── WinLook.Host/                 # Pure Win32 tray host, Keep Awake & WorkerSupervisor
    ├── WinLook/                      # Isolated WinUI 3 PreviewWindow, Explorer COM & previewers
    └── WinLook.Shared/               # Named-pipe IPC, SettingsService, EcoQoS & EnergySaverMonitor
```

---

## Troubleshooting

<details>
<summary><strong>Pressing Spacebar in File Explorer does not open a preview</strong></summary>

1. Right-click the WinLook tray icon and verify **Spacebar Quick Preview** is checked (and not paused after crashes).
2. Make sure a file or folder is actively selected inside the file list—WinLook intentionally ignores Spacebar when focus is inside the address bar, search box, navigation pane, or an inline file rename box.
3. If File Explorer is running elevated as Administrator while WinLook runs as a standard user, Windows UIPI blocks low-level keyboard hooks from observing elevated windows. Run both at the same privilege level.
</details>

<details>
<summary><strong>Word or Excel opens in WinLook's built-in viewer instead of Microsoft Office</strong></summary>

WinLook defaults to its crash-proof, instant built-in OpenXML viewers (`Pages Mode` for Word and virtualized grid for Excel) so large documents open reliably without freezing or spawning heavy Office COM servers. If Microsoft Office is installed on your PC, click the **Native Word** or **Native Excel** button in the preview header anytime to switch to the Windows Shell `IPreviewHandler`.
</details>

<details>
<summary><strong>Where are settings and diagnostic logs stored?</strong></summary>

- **Preferences:** `HKCU\Software\WinLook` (lightweight DWORD flags)
- **Startup entry (when enabled):** `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\WinLook`
- **Crash logs:** `%LocalAppData%\WinLook\crash.log` (auto-rotates at 256 KB to `crash.prev.log`)
</details>

---

## Contributing & Community

Contributions, bug reports, and format requests are welcome! Please read:
- [Contributing Guide](CONTRIBUTING.md)
- [Code of Conduct](CODE_OF_CONDUCT.md)
- [Security Policy](SECURITY.md)
- [Changelog](CHANGELOG.md)

## License

Licensed under the [MIT License](LICENSE).
