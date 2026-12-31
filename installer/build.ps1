param(
    [string]$Version = "",
    [switch]$RequireInstaller
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
Set-Location $root

$pubDir = Join-Path $root "publish\x64"
$stageHost = Join-Path $root "publish\_stage_host"
$stagePreview = Join-Path $root "publish\_stage_preview"

foreach ($d in @($pubDir, $stageHost, $stagePreview)) {
    if (Test-Path $d) { Remove-Item $d -Recurse -Force }
    New-Item -ItemType Directory -Path $d -Force | Out-Null
}

$versionPropsFile = Join-Path $root "Directory.Build.props"
if ([string]::IsNullOrWhiteSpace($Version)) {
    if (-not (Test-Path $versionPropsFile)) {
        throw "No -Version argument provided and single-source version file not found: $versionPropsFile"
    }
    [xml]$propsXml = Get-Content $versionPropsFile -Raw
    $Version = ($propsXml.Project.PropertyGroup.Version | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -First 1)
    if ([string]::IsNullOrWhiteSpace($Version)) {
        throw "Could not read <Version> from $versionPropsFile."
    }
    $Version = $Version.Trim()
}

$cleanVersion = $Version.Trim().TrimStart('v', 'V')
if ($cleanVersion -notmatch '^\d+\.\d+\.\d+([-.][0-9A-Za-z.]+)?$') {
    throw "Invalid SemVer version '$cleanVersion'. Expected format like 1.1.0 or 1.2.0-beta.1."
}
$numericVersion = ($cleanVersion -split '[-+]')[0]
Write-Host "Building WinLook version $cleanVersion (Assembly/FileVersion $numericVersion.0)"

$versionProps = @(
    "-p:Version=$cleanVersion",
    "-p:AssemblyVersion=$numericVersion.0",
    "-p:FileVersion=$numericVersion.0"
)

try {
    # Publish each executable to its own staging folder so MSBuild never clobbers the other's artifacts.
    dotnet publish src\WinLook.Host\WinLook.Host.csproj -c Release -r win-x64 -p:Platform=x64 @versionProps -o $stageHost
    if ($LASTEXITCODE) { throw "Host publish failed" }

    dotnet publish src\WinLook\WinLook.csproj -c Release -r win-x64 -p:Platform=x64 @versionProps -o $stagePreview
    if ($LASTEXITCODE) { throw "Preview worker publish failed" }

    # Merge into publish\x64 (Preview first, then Host).
    Copy-Item (Join-Path $stagePreview '*') -Destination $pubDir -Recurse -Force
    Copy-Item (Join-Path $stageHost '*') -Destination $pubDir -Recurse -Force
}
finally {
    foreach ($d in @($stageHost, $stagePreview)) {
        if (Test-Path $d) { Remove-Item $d -Recurse -Force }
    }
}

# dotnet publish for unpackaged WinUI 3 apps omits compiled XAML (.xbf) and PRI resources.
# Copy them from the matching build output directory so PreviewWindow loads cleanly.
$binDir = Join-Path $root "src\WinLook\bin\x64\Release\net11.0-windows10.0.26100.0\win-x64"
Get-ChildItem $binDir -Recurse -File -Include *.xbf, *.pri | ForEach-Object {
    $rel = $_.FullName.Substring($binDir.Length).TrimStart('\', '/')
    $dest = Join-Path $pubDir $rel
    $destParent = Split-Path $dest -Parent
    if (-not (Test-Path $destParent)) { New-Item -ItemType Directory -Path $destParent -Force | Out-Null }
    Copy-Item $_.FullName -Destination $dest -Force
}

# Tier 1 storage pruning: remove unused locale MUI dirs (keep en-us), WebView2 binaries, and unused WinAppSDK metadata/projections.
Get-ChildItem -Path $pubDir -Directory | Where-Object {
    $_.Name -match '^[a-z]{2,3}(-[A-Za-z0-9]+)+$' -and $_.Name -ne 'en-us'
} | Remove-Item -Recurse -Force

$prunePatterns = @(
    'Microsoft.Web.WebView2.*',
    'WebView2Loader.dll',
    'Microsoft.Security.Authentication.OAuth.*',
    'Microsoft.Windows.PushNotifications.*',
    'Microsoft.Windows.Storage.Pickers.*',
    'Microsoft.Windows.Security.AccessControl.*',
    'Microsoft.Windows.BadgeNotifications.*',
    'Microsoft.Windows.Media.Capture.*',
    'RestartAgent.exe',
    '*.pdb',
    '*.xml'
)
foreach ($pattern in $prunePatterns) {
    Get-ChildItem -Path $pubDir -Filter $pattern -File -ErrorAction SilentlyContinue | Remove-Item -Force
}

foreach ($required in @("WinLook.exe", "WinLook.Preview.exe", "App.xbf", "WinLook.Preview.pri", "Views\PreviewWindow.xbf", "Views\UpdateWindow.xbf")) {
    $p = Join-Path $pubDir $required
    if (-not (Test-Path $p)) { throw "Missing required artifact in publish output: $required" }
}

$allFiles = Get-ChildItem -Path $pubDir -Recurse -File
$totalMB = [math]::Round(($allFiles | Measure-Object Length -Sum).Sum / 1MB, 2)
Write-Host "TOTAL publish\x64: $totalMB MB across $($allFiles.Count) files"

$iscc = $env:ISCC_PATH
if (-not $iscc -or -not (Test-Path $iscc)) { $iscc = "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe" }
if (-not (Test-Path $iscc)) { $iscc = "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe" }
if (-not (Test-Path $iscc)) { $iscc = "$env:ProgramFiles\Inno Setup 6\ISCC.exe" }
if (-not (Test-Path $iscc)) {
    $cmd = Get-Command iscc.exe -ErrorAction SilentlyContinue
    if ($cmd) { $iscc = $cmd.Source }
}

if (-not (Test-Path $iscc)) {
    if ($RequireInstaller) {
        throw "Inno Setup compiler (ISCC.exe) not found."
    }
    Write-Host "Inno Setup compiler (ISCC.exe) not found; skipping installer packaging."
} else {
    $isccArgs = @(
        "/DAppVersion=$cleanVersion",
        "installer\WinLook.iss"
    )
    & $iscc @isccArgs
    if ($LASTEXITCODE) { throw "iscc failed" }
}
