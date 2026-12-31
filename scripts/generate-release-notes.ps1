<#
.SYNOPSIS
Generates Keep-a-Changelog Markdown release notes from Git commits since the previous v* tag.

.DESCRIPTION
Zero-dependency PowerShell script compatible with both Windows PowerShell 5.1 and PowerShell 7+.
Finds the latest previous v* tag merged into TargetRef (excluding CurrentTag), collects non-merge
commit subjects, filters release/merge noise, deduplicates entries, and groups them into
### Added, ### Changed, ### Fixed, and ### Removed sections.
#>
[CmdletBinding()]
param(
    [string]$CurrentTag = "",
    [string]$TargetRef = "HEAD",
    [string]$FromTag = "",
    [string]$OutputPath = "",
    [string]$GitPath = ""
)

$ErrorActionPreference = 'Stop'

function Resolve-GitExecutable {
    param([string]$PreferredPath)

    if (-not [string]::IsNullOrWhiteSpace($PreferredPath)) {
        if (Test-Path $PreferredPath) { return $PreferredPath }
        throw "Specified Git executable not found: $PreferredPath"
    }

    $cmd = Get-Command git -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }

    $fallbacks = @(
        "C:\Program Files\Git\cmd\git.exe",
        "C:\Program Files\Git\bin\git.exe",
        "C:\Program Files (x86)\Git\cmd\git.exe",
        "$env:LOCALAPPDATA\Programs\Git\cmd\git.exe",
        "$env:LOCALAPPDATA\Atlassian\SourceTree\git_local\cmd\git.exe"
    )
    foreach ($candidate in $fallbacks) {
        if ($candidate -and (Test-Path $candidate)) {
            return $candidate
        }
    }

    throw "Git executable not found in PATH or standard installation locations."
}

function Invoke-GitLines {
    param(
        [string]$GitExe,
        [string[]]$Arguments
    )

    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $GitExe
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.WorkingDirectory = (Get-Location).Path
    $psi.StandardOutputEncoding = New-Object System.Text.UTF8Encoding($false)
    $psi.StandardErrorEncoding = New-Object System.Text.UTF8Encoding($false)

    $escapedArgs = foreach ($arg in $Arguments) {
        if ($arg -match '[\s"]') {
            '"' + ($arg -replace '"', '\"') + '"'
        } else {
            $arg
        }
    }
    $psi.Arguments = ($escapedArgs -join ' ')

    $proc = [System.Diagnostics.Process]::Start($psi)
    $stdout = $proc.StandardOutput.ReadToEnd()
    $stderr = $proc.StandardError.ReadToEnd()
    $proc.WaitForExit()

    if ($proc.ExitCode -ne 0) {
        throw "git $($psi.Arguments) failed (exit $($proc.ExitCode)): $($stderr.Trim())"
    }

    if ([string]::IsNullOrEmpty($stdout)) {
        return @()
    }

    return @($stdout -split "\r?\n" | Where-Object { $_ -ne "" })
}

function Format-BulletText {
    param([string]$Text)

    $clean = ($Text -replace '\s+', ' ').Trim()
    if ([string]::IsNullOrEmpty($clean)) { return "" }

    if ($clean.Length -ge 1 -and $clean[0] -cmatch '[a-z]') {
        $clean = $clean.Substring(0, 1).ToUpperInvariant() + $clean.Substring(1)
    }

    return $clean
}

function Test-NoiseCommit {
    param([string]$Subject)

    $s = $Subject.Trim()
    if ([string]::IsNullOrWhiteSpace($s)) { return $true }

    # Merge subjects that slipped through as squash/manual commits.
    if ($s -match '^(?i)merge\s+(branch|pull request|remote-tracking|tag)\b') { return $true }

    # Bare version tags like "v1.2.0" or "1.2.0".
    if ($s -match '^(?i)v?\d+\.\d+\.\d+([-.][0-9A-Za-z.]+)?$') { return $true }

    # Release/version bump and changelog-only noise (without filtering real fixes like "release bugfix").
    if ($s -match '^(?i)chore\(release\):') {
        return $true
    }
    if ($s -match '^(?i)(chore:\s*)?(bump(\s+version)?|prepare(\s+for)?\s+release|set\s+version|update\s+version)\b') {
        return $true
    }
    if ($s -match '^(?i)(chore:\s*)?release(\s+v?\d+\.\d+\.\d+.*)?$') {
        return $true
    }
    if ($s -match '^(?i)(chore(\(changelog\))?:\s*)?update(d)?\s+changelog\b') {
        return $true
    }

    return $false
}

function Get-CommitEntry {
    param([string]$Subject)

    $trimmed = ($Subject -replace '\s+', ' ').Trim()
    if (Test-NoiseCommit -Subject $trimmed) {
        return $null
    }

    $section = "Changed"
    $text = $trimmed

    # 1. Conventional Commits: type(scope)!: description
    if ($trimmed -match '^(?<type>[a-zA-Z]+)(?:\((?<scope>[^)]+)\))?(?<breaking>!)?:\s*(?<desc>.+)$') {
        $type = $Matches['type'].ToLowerInvariant()
        $scope = if ($Matches['scope']) { $Matches['scope'].Trim() } else { "" }
        $isBreaking = -not [string]::IsNullOrEmpty($Matches['breaking'])
        $desc = Format-BulletText -Text $Matches['desc']

        if ([string]::IsNullOrWhiteSpace($desc)) { return $null }

        switch ($type) {
            'feat'      { $section = 'Added' }
            'feature'   { $section = 'Added' }
            'add'       { $section = 'Added' }
            'fix'       { $section = 'Fixed' }
            'bugfix'    { $section = 'Fixed' }
            'hotfix'    { $section = 'Fixed' }
            'remove'    { $section = 'Removed' }
            'deprecate' { $section = 'Removed' }
            'revert'    {
                if ($desc -match '(?i)\b(remov|drop|delet)') { $section = 'Removed' }
                else { $section = 'Fixed' }
            }
            default     { $section = 'Changed' }
        }

        if ($isBreaking -and -not [string]::IsNullOrEmpty($scope)) {
            $text = "**Breaking ($scope):** $desc"
        } elseif ($isBreaking) {
            $text = "**Breaking:** $desc"
        } elseif (-not [string]::IsNullOrEmpty($scope)) {
            $text = "**${scope}:** $desc"
        } else {
            $text = $desc
        }
    }
    else {
        # 2. Plain commit message keyword heuristics (Fixed -> Removed -> Added -> Changed).
        $text = Format-BulletText -Text $trimmed

        if ($trimmed -match '(?i)\b(fix(e[sd]|ing|s)?|bug\s*fix(e[sd]|es|s)?|hotfix|resolv(e|ed|es|ing)|patch(ed|es|ing)?|repair(ed|s|ing)?)\b') {
            $section = 'Fixed'
        }
        elseif ($trimmed -match '(?i)\b(remov(e|ed|es|ing)|drop(ped|ping|s)?|delet(e|ed|es|ing)|deprecat(e|ed|es|ing))\b') {
            $section = 'Removed'
        }
        elseif ($trimmed -match '(?i)\b(add(ed|ing|s)?|implement(ed|ing|s)?|introduc(e|ed|es|ing)|new\s+feature|support(ed|ing)?)\b') {
            $section = 'Added'
        }
        else {
            $section = 'Changed'
        }
    }

    return [PSCustomObject]@{
        Section = $section
        Text    = $text
    }
}

$gitExe = Resolve-GitExecutable -PreferredPath $GitPath

# Determine previous release tag merged into TargetRef.
$previousTag = $FromTag.Trim()
if ([string]::IsNullOrWhiteSpace($previousTag)) {
    $mergedTags = Invoke-GitLines -GitExe $gitExe -Arguments @('tag', '--merged', $TargetRef, '--list', 'v*', '--sort=-v:refname')
    $excludeTags = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)

    if (-not [string]::IsNullOrWhiteSpace($CurrentTag)) {
        [void]$excludeTags.Add($CurrentTag.Trim())
    } else {
        # When invoked locally without -CurrentTag, skip tags pointing directly at TargetRef so the range covers the latest release.
        $headTags = Invoke-GitLines -GitExe $gitExe -Arguments @('tag', '--points-at', $TargetRef, '--list', 'v*')
        foreach ($ht in $headTags) {
            [void]$excludeTags.Add($ht.Trim())
        }
    }

    foreach ($t in $mergedTags) {
        $candidate = $t.Trim()
        if (-not [string]::IsNullOrWhiteSpace($candidate) -and -not $excludeTags.Contains($candidate)) {
            $previousTag = $candidate
            break
        }
    }
}

$range = if (-not [string]::IsNullOrWhiteSpace($previousTag)) {
    "$previousTag..$TargetRef"
} else {
    $TargetRef
}

$subjects = Invoke-GitLines -GitExe $gitExe -Arguments @('log', '--no-merges', '--pretty=format:%s', $range)

$buckets = [ordered]@{
    Added   = New-Object 'System.Collections.Generic.List[string]'
    Changed = New-Object 'System.Collections.Generic.List[string]'
    Fixed   = New-Object 'System.Collections.Generic.List[string]'
    Removed = New-Object 'System.Collections.Generic.List[string]'
}

$seen = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)

foreach ($subject in $subjects) {
    $entry = Get-CommitEntry -Subject $subject
    if ($null -eq $entry) { continue }

    $dedupeKey = ($entry.Text.TrimEnd('.')).Trim()
    if ($seen.Add($dedupeKey)) {
        $buckets[$entry.Section].Add($entry.Text)
    }
}

$lines = New-Object 'System.Collections.Generic.List[string]'
foreach ($sectionName in $buckets.Keys) {
    $items = $buckets[$sectionName]
    if ($items.Count -eq 0) { continue }

    if ($lines.Count -gt 0) {
        $lines.Add("")
    }
    $lines.Add("### $sectionName")
    foreach ($item in $items) {
        $lines.Add("- $item")
    }
}

if ($lines.Count -eq 0) {
    $lines.Add("### Changed")
    $lines.Add("- Maintenance and stability improvements.")
}

$markdown = ($lines -join "`n")

if (-not [string]::IsNullOrWhiteSpace($OutputPath)) {
    $parentDir = Split-Path -Path $OutputPath -Parent
    if (-not [string]::IsNullOrWhiteSpace($parentDir) -and -not (Test-Path $parentDir)) {
        New-Item -ItemType Directory -Path $parentDir -Force | Out-Null
    }
    [System.IO.File]::WriteAllText($OutputPath, $markdown + "`n", (New-Object System.Text.UTF8Encoding($false)))
} else {
    Write-Output $markdown
}
