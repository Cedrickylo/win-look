# Contributing to WinLook

Thank you for your interest in contributing to **WinLook**!

## Development Setup

1. Install **Windows 11** (x64 or ARM64), the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0), and the [Windows App Runtime](https://learn.microsoft.com/windows/apps/windows-app-sdk/downloads).
2. *(Optional, for installer packaging)* Install [Inno Setup 6.6+](https://jrsoftware.org/isinfo.php).
3. Clone the repository:
   ```powershell
   git clone https://github.com/Cedrickylo/win-look.git
   cd win-look
   ```
4. Build the solution:
   ```powershell
   dotnet build WinLook.slnx -c Release -p:Platform=x64
   ```
5. Publish and optionally package the installer:
   ```powershell
   .\installer\build.ps1
   ```

## Architecture Overview

- **`src/WinLook.Host`** (`WinLook.exe`): Lightweight pure Win32 tray host, `SetThreadExecutionState` Keep Awake manager, startup registry integration, and `WorkerSupervisor`. Runs permanently in Windows 11 Efficiency Mode (EcoQoS).
- **`src/WinLook`** (`WinLook.Preview.exe`): Isolated WinUI 3 Quick Preview worker, `WH_KEYBOARD_LL` keyboard hook, `IShellWindows`/`IFolderView` File Explorer & Desktop integration, and read-only previewers.
- **`src/WinLook.Shared`**: Shared IPC protocol, `SettingsService`, `EnergySaverMonitor`, `ResourceOptimizer`, and `CrashLogger`.

## Pull Request Guidelines

- Keep `dotnet build WinLook.slnx -c Release -p:Platform=x64` at **0 errors** (and avoid introducing new warnings).
- Respect **low-resource design**: avoid polling timers, keep all previewers strictly read-only with bounded memory, and preserve Windows 11 EcoQoS and Energy Saver behavior.
- Never inject shell extensions into `explorer.exe` or require UAC elevation.
- Test both **Dark** and **Light** Windows 11 themes, high-DPI scaling, and Explorer tabbed navigation when touching UI or shell code.
- Focus each PR on one clear feature or bug fix.
