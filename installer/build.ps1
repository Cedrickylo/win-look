$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
Set-Location $root

if (Test-Path publish\x64) { Remove-Item publish\x64 -Recurse -Force }
dotnet publish src\WinLook\WinLook.csproj -c Release -r win-x64 -p:Platform=x64 -o publish\x64
if ($LASTEXITCODE) { throw "publish failed" }

# dotnet publish for unpackaged WinUI 3 apps omits compiled XAML (.xbf) and PRI resources.
# Copy them from the matching build output directory so PreviewWindow loads cleanly.
$binDir = Join-Path $root "src\WinLook\bin\x64\Release\net11.0-windows10.0.26100.0\win-x64"
$pubDir = Join-Path $root "publish\x64"
Get-ChildItem $binDir -Recurse -File -Include *.xbf, *.pri | ForEach-Object {
    $rel = $_.FullName.Substring($binDir.Length).TrimStart('\', '/')
    $dest = Join-Path $pubDir $rel
    $destParent = Split-Path $dest -Parent
    if (-not (Test-Path $destParent)) { New-Item -ItemType Directory -Path $destParent -Force | Out-Null }
    Copy-Item $_.FullName -Destination $dest -Force
}

foreach ($required in @("WinLook.exe", "App.xbf", "WinLook.pri", "Views\PreviewWindow.xbf")) {
    $p = Join-Path $pubDir $required
    if (-not (Test-Path $p)) { throw "Missing required WinUI artifact in publish output: $required" }
}

$iscc = "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
if (-not (Test-Path $iscc)) { $iscc = "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe" }
& $iscc installer\WinLook.iss
if ($LASTEXITCODE) { throw "iscc failed" }

