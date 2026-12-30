# Security Policy

## Architecture & Safety Model

**WinLook** is built around strict user-mode execution, read-only file inspection, and process isolation:
- **User-Mode Only:** Runs completely in standard Windows user mode with no kernel drivers, no Windows Shell extensions injected into `explorer.exe`, and no UAC elevation required to install or run.
- **Process Isolation:** The Win32 tray and Keep Awake host (`WinLook.exe`) runs separately from the WinUI 3 Quick Preview worker (`WinLook.Preview.exe`). Communication uses a current-user-only named pipe (`PipeOptions.CurrentUserOnly`), and the worker is bound to a Win32 Job Object (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`) to prevent orphaned processes.
- **Read-Only Previewing:** File previewers open targets read-only (`FileAccess.Read`) with bounded memory caps (viewport-capped WIC image decoding, single-page PDF rendering, 256 KB initial text streaming, header-only archive inspection with zero extraction to disk).
- **Zero Telemetry & Offline Operation:** WinLook makes no outbound network requests and collects no telemetry or analytics. User preferences are stored locally under `HKCU\Software\WinLook`, and diagnostic crash logs are written locally to `%LocalAppData%\WinLook\crash.log`.

## Supported Versions

| Version | Supported |
| :--- | :---: |
| `1.0.x` (.NET 11 / Windows App SDK 2.7) | Yes |

## Reporting a Vulnerability

If you discover a security issue (such as unsafe archive/OpenXML parsing, IPC privilege issues, unintended file writes, or installer vulnerabilities), please **do not** open a public issue with exploit details. Instead, use GitHub's private vulnerability reporting on [Cedrickylo/win-look/security/advisories](https://github.com/Cedrickylo/win-look/security/advisories) or contact the maintainer directly. Please include:
- A clear description of the issue and affected files or version
- Steps to reproduce (and a minimal sample file if parser-related)
- Any suggested fix or mitigation
