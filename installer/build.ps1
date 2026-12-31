param(
    [string]$Version = "",
    [ValidateSet("Online", "Offline", "All")]
    [string]$BuildMode = "All",
    [switch]$RequireInstaller
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
Set-Location $root

$pubDir = Join-Path $root "publish\x64"
$stageHost = Join-Path $root "publish\_stage_host"
$stagePreview = Join-Path $root "publish\_stage_preview"
$prereqDir = Join-Path $PSScriptRoot "prereqs\x64"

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
Write-Host "Building WinLook version $cleanVersion (Assembly/FileVersion $numericVersion.0) [Mode: $BuildMode]"

$versionProps = @(
    "-p:Version=$cleanVersion",
    "-p:AssemblyVersion=$numericVersion.0",
    "-p:FileVersion=$numericVersion.0"
)

function Resolve-WingetInstallerInfo {
    param(
        [string]$PackageId,
        [string]$FallbackUrl,
        [string]$FallbackSha256
    )

    $resolvedUrl = $FallbackUrl
    $resolvedSha = $FallbackSha256

    try {
        $wingetCmd = Get-Command winget.exe -ErrorAction SilentlyContinue
        if ($wingetCmd) {
            $output = & $wingetCmd.Source show --id $PackageId --exact --accept-source-agreements 2>$null
            if ($LASTEXITCODE -eq 0 -and $output) {
                $text = $output -join "`n"
                $urlMatch = [Regex]::Match($text, '(?m)^\s*Installer Url:\s*(\S+)\s*$')
                $shaMatch = [Regex]::Match($text, '(?m)^\s*Installer SHA256:\s*([0-9A-Fa-f]{64})\s*$')
                if ($urlMatch.Success -and $shaMatch.Success) {
                    $resolvedUrl = $urlMatch.Groups[1].Value.Trim()
                    $resolvedSha = $shaMatch.Groups[1].Value.Trim().ToLowerInvariant()
                }
            }
        }
    } catch {
        Write-Host "Note: Could not query winget for $PackageId; using pinned fallback URL."
    }

    return [PSCustomObject]@{
        Url = $resolvedUrl
        Sha256 = $resolvedSha.ToLowerInvariant()
    }
}

function Ensure-PrerequisiteBinary {
    param(
        [string]$Name,
        [string]$PackageId,
        [string]$DestPath,
        [string]$FallbackUrl,
        [string]$FallbackSha256
    )

    $info = Resolve-WingetInstallerInfo -PackageId $PackageId -FallbackUrl $FallbackUrl -FallbackSha256 $FallbackSha256

    if (Test-Path $DestPath) {
        $existingHash = (Get-FileHash -Path $DestPath -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($existingHash -eq $info.Sha256) {
            Write-Host "Using cached $Name ($([math]::Round((Get-Item $DestPath).Length / 1MB, 1)) MB, SHA-256 verified)."
            return
        }
        Write-Host "Cached $Name hash mismatch; re-downloading..."
        Remove-Item $DestPath -Force
    }

    $destDir = Split-Path $DestPath -Parent
    if (-not (Test-Path $destDir)) { New-Item -ItemType Directory -Path $destDir -Force | Out-Null }

    $tempPath = "$DestPath.download"
    if (Test-Path $tempPath) { Remove-Item $tempPath -Force }

    Write-Host "Downloading $Name from $($info.Url)..."
    $prevProgress = $ProgressPreference
    $ProgressPreference = 'SilentlyContinue'
    try {
        Invoke-WebRequest -Uri $info.Url -OutFile $tempPath -UseBasicParsing
    } finally {
        $ProgressPreference = $prevProgress
    }

    $actualHash = (Get-FileHash -Path $tempPath -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actualHash -ne $info.Sha256) {
        Remove-Item $tempPath -Force -ErrorAction SilentlyContinue
        throw "$Name SHA-256 verification failed! Expected $($info.Sha256), got $actualHash."
    }

    Move-Item -Path $tempPath -Destination $DestPath -Force
    Write-Host "Verified $Name ($([math]::Round((Get-Item $DestPath).Length / 1MB, 1)) MB)."
}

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
# Copy them from the matching build output directory so PreviewWindow, UpdateWindow & AboutWindow load cleanly.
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

foreach ($required in @("WinLook.exe", "WinLook.Preview.exe", "App.xbf", "WinLook.Preview.pri", "Views\PreviewWindow.xbf", "Views\UpdateWindow.xbf", "Views\AboutWindow.xbf")) {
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
    if ($BuildMode -in @("Online", "All")) {
        Write-Host "Packaging Online (slim) installer..."
        $onlineArgs = @(
            "/DAppVersion=$cleanVersion",
            "installer\WinLook.iss"
        )
        & $iscc @onlineArgs
        if ($LASTEXITCODE) { throw "iscc failed for Online installer" }
    }

    if ($BuildMode -in @("Offline", "All")) {
        Write-Host "Preparing offline prerequisite redistributables..."
        Ensure-PrerequisiteBinary `
            -Name "Microsoft .NET 11 Runtime (x64)" `
            -PackageId "Microsoft.DotNet.Runtime.11" `
            -DestPath (Join-Path $prereqDir "dotnet-runtime-11-win-x64.exe") `
            -FallbackUrl "https://download.microsoft.com/download/a76216d3-664c-4cde-9d9f-89ab47f222fd/94b45785-2d0b-457d-96c0-5b719e1b6efb/dotnet-runtime-11.0.1-win-x64.exe" `
            -FallbackSha256 "5f007d8943c9d330fb229468a91e89aae7e56842772056fd01d306e8d52e60e6"

        Ensure-PrerequisiteBinary `
            -Name "Windows App Runtime 2.7 (x64)" `
            -PackageId "Microsoft.WindowsAppRuntime.2" `
            -DestPath (Join-Path $prereqDir "windowsappruntimeinstall-x64.exe") `
            -FallbackUrl "https://aka.ms/windowsappsdk/2.7/2.7.2/windowsappruntimeinstall-x64.exe" `
            -FallbackSha256 "868f590fb7c3d714f00de4131b2c2b7108147fe3f52e4c6cb00a343918305f4f"

        Write-Host "Packaging Offline (bundled prerequisites) installer..."
        $offlineArgs = @(
            "/DAppVersion=$cleanVersion",
            "/DOfflineBundle=1",
            "installer\WinLook.iss"
        )
        & $iscc @offlineArgs
        if ($LASTEXITCODE) { throw "iscc failed for Offline installer" }
    }
}
