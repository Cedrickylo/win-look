# Changelog

All notable changes to **WinLook** are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [1.1.0] - 2026-12-31

### Added
- **Background GitHub Releases Auto-Updater:** Checks `Cedrickylo/win-look` releases asynchronously in the background via a zero-polling one-shot timer and conditional `ETag` (`304 Not Modified`) caching so the app never hangs or wastes rate limits.
- **Flexible Update Schedule & Offline Safety:** Choose automatic check presets (**Off**, **Every Day**, **3 Days**, **7 Days**, **14 Days**, **30 Days**) or any **custom day interval (`1–365` days)**, or trigger a manual check anytime from the tray menu. Automatically skips checks cleanly when offline without errors and defers until internet returns.
- **Silent Native Windows 11 Update Notifications:** Displays a silent-by-default native Windows 11 toast notification via Windows App SDK (`AppNotificationManager`) with one-click **Update Now** and **Release Notes** actions—obeying Focus Assist / Do Not Disturb and configurable between **Silent**, **With Sound**, or **Tray Menu Only**.
- **Native WinUI 3 Updates & Release Notes Window:** Mica-styled Windows 11 dialog with Dark/Light theme sync, formatted native XAML GitHub release notes (zero WebView2), update settings panel, **Skip This Version**, and a **Download & Update** button with live progress and cancellation.
- **SHA-256 Verified In-App Auto-Update:** Downloads the matching release package, verifies its SHA-256 digest against `SHA256SUMS.txt`, and automatically upgrades and relaunches WinLook hands-free for both **Per-User Installer** (silent Inno Setup with `/AUTOUPDATE=1`, no UAC) and **Portable ZIP** editions.

## [1.0.0] - 2026-12-30

### Added
- **Isolated Two-Process Architecture:** Pure Win32 tray and Keep Awake host (`WinLook.exe`) supervising an isolated WinUI 3 preview worker (`WinLook.Preview.exe`) over current-user named pipes and a Win32 `KILL_ON_JOB_CLOSE` Job Object, with automatic exponential-backoff crash recovery and a 5-crashes-in-60s circuit breaker.
- **Spacebar Quick Preview:** Press `Space` on any selected item in Windows 11 File Explorer (including multi-tab windows) or Desktop to preview instantaneously; scrub continuously across files with Arrow keys (~50 ms debounced hot-swap, 2D spatial navigation for icon/tile views) and close with `Space` or `Esc`.
- **Native Windows 11 Fluent UI:** Mica backdrop with smooth solid fallback transitions, automatic Dark/Light theme and accent sync, per-monitor DPI scaling, auto-resize to content, Virtual Desktop pinning, and Explorer-style header/status chrome (`Open with`, `Open`, `Share`, `Pin on top`, `Close`).
- **Built-In Read-Only Previewers:**
  - **Images & Camera RAW:** Viewport-capped native WIC decoding (`.png`, `.jpg`, `.webp`, `.heic`, `.avif`, `.gif`, `.bmp`, `.tif`, `.ico`, `.dng`, `.cr2`, `.nef`, `.arw`, `.rw2`, `.psd`, `.xcf`) plus `.svg` rendering and animated GIF/WebP playback.
  - **Video & Audio:** Native `MediaPlayerElement` playback with optional auto-play and native Windows `StorageFile` audio metadata + embedded album art cards.
  - **PDF Documents:** Direct2D single-page rendering via `Windows.Data.Pdf` with zoom (`0.5×`–`3.0×`) and `Page Up` / `Page Down` navigation.
  - **Office Documents:** Crash-proof native OpenXML previewers for Word (`.docx`/`.docm` paginated view with embedded images & light/dark page toggle), Excel (`.xlsx`/`.xlsm` UI-virtualized grid with sheet tabs & light/dark sheet toggle), and PowerPoint (`.pptx`/`.pptm`/`.ppsx` visual slide deck with wheel/swipe navigation), plus optional native Shell `IPreviewHandler` view.
  - **Text & Source Code:** Streaming monospace viewer capped at 256 KB with BOM/UTF-8 detection and on-demand **Load rest** expansion.
  - **Archives & Disc Images:** Header-only, zero-extraction Details ListView for `.zip`, `.7z`, `.rar`, `.tar`, `.gz`, `.tgz`, `.bz2`, `.xz`, and `.iso` (ISO 9660 / Joliet).
  - **Fonts:** Direct header parsing and live DirectWrite specimen cards for `.ttf`, `.otf`, `.woff`, and `.woff2`.
  - **Folders & Unknown Binaries:** Native shell icon summary card with metadata, attributes, and on-demand **SHA-256** hash computation.
- **Built-In Keep Awake:** Win32 `SetThreadExecutionState` sleep prevention with **Keep System Awake** and **Keep Display Awake** modes, **Indefinite / 30 min / 1 hr / 2 hr** presets, and dynamic taskbar-theme-aware tray icons.
- **Windows 11 EcoQoS & Energy Saver Integration:** Permanent EcoQoS on the Win32 host, idle EcoQoS + heap/working-set trimming on the preview worker, kernel `NtSuspendProcess` pause when Quick Preview is toggled off, and zero-polling Windows 11 24H2+ `GUID_ENERGY_SAVER_STATUS` / legacy Battery Saver monitoring.
- **Per-User Dark-Mode Installer:** Compact Inno Setup 6.6+ installer (`WinLook-Setup-1.0.0-x64.exe`) with optional **Run on Startup**, clean process teardown on upgrade/uninstall, and no UAC elevation required.
