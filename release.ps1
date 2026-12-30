#Requires -Version 7.0
<#
.SYNOPSIS
    Validates, builds, tests, deterministically packages, and optionally publishes dual Inspect Export releases
    (SPT 5.0 client mod zip + companion Blender 4.2+/5.3+ extension zip).
#>
param(
    [switch]$PackageOnly,
    [switch]$SkipTests,
    [switch]$Overwrite,
    [string]$TagName,
    [string[]]$ZipPaths,
    [string]$OutputDir
)

$ErrorActionPreference = "Stop"
$PSNativeCommandUseErrorActionPreference = $true

$repoRoot = $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($repoRoot)) {
    $repoRoot = (Get-Location).ProviderPath
}

$slnPath = [System.IO.Path]::Combine($repoRoot, "InspectExport.sln")
$pluginCsprojPath = [System.IO.Path]::Combine($repoRoot, "src", "InspectExport.Plugin", "InspectExport.Plugin.csproj")
$manifestPath = [System.IO.Path]::Combine($repoRoot, "blender", "inspect_export", "blender_manifest.toml")
$blenderDir = [System.IO.Path]::Combine($repoRoot, "blender", "inspect_export")
$blenderLicensePath = [System.IO.Path]::Combine($blenderDir, "LICENSE")
$rootLicensePath = [System.IO.Path]::Combine($repoRoot, "LICENSE")
$readmePath = [System.IO.Path]::Combine($repoRoot, "README.md")
$changelogPath = [System.IO.Path]::Combine($repoRoot, "CHANGELOG.md")

$distDir = if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    [System.IO.Path]::Combine($repoRoot, "dist")
} else {
    [System.IO.Path]::GetFullPath($OutputDir)
}

$semverPattern = '^\d+\.\d+\.\d+$'
$forgeGuidPattern = '^[a-z0-9-]+(\.[a-z0-9-]+)*$'
$fixedZipUtc = [System.DateTimeOffset]::new(2026, 1, 1, 0, 0, 0, [System.TimeSpan]::Zero)
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)

foreach ($required in @($slnPath, $pluginCsprojPath, $manifestPath, $blenderLicensePath, $rootLicensePath, $readmePath, $changelogPath)) {
    if (-not (Test-Path -LiteralPath $required -PathType Leaf)) {
        throw "Required file not found: '$required'"
    }
}

# 1. Validate version & GUID parity across project, Blender manifest, and CHANGELOG.md
[xml]$pluginXml = [System.IO.File]::ReadAllText($pluginCsprojPath, [System.Text.Encoding]::UTF8)
$versionNode = $pluginXml.SelectSingleNode("/Project/PropertyGroup/Version")
$guidNode = $pluginXml.SelectSingleNode("/Project/PropertyGroup/BepInExPluginGuid")

$version = if ($null -ne $versionNode) { $versionNode.InnerText.Trim() } else { "" }
$guid = if ($null -ne $guidNode) { $guidNode.InnerText.Trim() } else { "" }

if ($version -notmatch $semverPattern) {
    throw "Invalid <Version> '$version' in '$pluginCsprojPath' (expected bare SemVer X.Y.Z)."
}
if ($guid -notmatch $forgeGuidPattern) {
    throw "Invalid <BepInExPluginGuid> '$guid' in '$pluginCsprojPath' (must match Forge Mod::GUID_REGEX)."
}

$manifestText = [System.IO.File]::ReadAllText($manifestPath, [System.Text.Encoding]::UTF8)
$manifestVersionMatch = [regex]::Match($manifestText, '(?m)^\s*version\s*=\s*"([^"]+)"\s*$')
$manifestIdMatch = [regex]::Match($manifestText, '(?m)^\s*id\s*=\s*"([^"]+)"\s*$')
if (-not $manifestVersionMatch.Success -or -not $manifestIdMatch.Success) {
    throw "Could not parse id/version from '$manifestPath'."
}
$manifestVersion = $manifestVersionMatch.Groups[1].Value.Trim()
$manifestId = $manifestIdMatch.Groups[1].Value.Trim()
if ($manifestId -cne "inspect_export") {
    throw "Unexpected extension id '$manifestId' in '$manifestPath' (expected 'inspect_export')."
}
if ($manifestVersion -cne $version) {
    throw "Version mismatch: blender_manifest.toml has '$manifestVersion', InspectExport.Plugin.csproj has '$version'."
}

$rootLicenseText = [System.IO.File]::ReadAllText($rootLicensePath, [System.Text.Encoding]::UTF8)
if ($rootLicenseText -notmatch '(?m)^MIT License\b') {
    throw "Root LICENSE must be MIT License for the SPT 5.0 client mod."
}
$blenderLicenseText = [System.IO.File]::ReadAllText($blenderLicensePath, [System.Text.Encoding]::UTF8)
if ($blenderLicenseText -notmatch 'GNU GENERAL PUBLIC LICENSE' -or $blenderLicenseText -notmatch 'Version 3') {
    throw "blender/inspect_export/LICENSE must be GNU GPL v3.0 to match blender_manifest.toml (SPDX:GPL-3.0-or-later)."
}

$changelogText = [System.IO.File]::ReadAllText($changelogPath, [System.Text.Encoding]::UTF8) -replace "`r`n", "`n"
$escapedVer = [regex]::Escape($version)
$sectionMatches = [regex]::Matches($changelogText, "(?m)^## \[$escapedVer\](?:\s+-\s+.*)?$")
if ($sectionMatches.Count -ne 1) {
    throw "Expected exactly one '## [$version]' section in CHANGELOG.md, found $($sectionMatches.Count)."
}

$sectionStart = $sectionMatches[0].Index + $sectionMatches[0].Length
$nextHeading = [regex]::Match($changelogText.Substring($sectionStart), '(?m)^## \[')
$changelogSection = if ($nextHeading.Success) {
    $changelogText.Substring($sectionStart, $nextHeading.Index).Trim()
} else {
    $changelogText.Substring($sectionStart).Trim()
}
if ([string]::IsNullOrWhiteSpace($changelogSection) -or $changelogSection -match '\bTODO\b') {
    throw "CHANGELOG.md section for '## [$version]' is empty or contains TODO."
}

if (-not [string]::IsNullOrWhiteSpace($TagName)) {
    $normalizedTag = if ($TagName.StartsWith("v")) { $TagName.Substring(1) } else { $TagName }
    if ($normalizedTag -cne $version) {
        throw "Tag '$TagName' does not match project version '$version'."
    }
}

$modZipName = "InspectExport-$version-spt5.0-mod.zip"
$blenderZipName = "InspectExport-$version-blender-extension.zip"

function New-DeterministicZip {
    param(
        [Parameter(Mandatory = $true)][string]$DestinationPath,
        [Parameter(Mandatory = $true)][hashtable]$EntryMap
    )

    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem

    $parent = [System.IO.Path]::GetDirectoryName($DestinationPath)
    if (-not [string]::IsNullOrWhiteSpace($parent)) {
        [System.IO.Directory]::CreateDirectory($parent) | Out-Null
    }
    if (Test-Path -LiteralPath $DestinationPath) {
        Remove-Item -LiteralPath $DestinationPath -Force
    }

    [string[]]$sortedKeys = @($EntryMap.Keys | ForEach-Object { [string]$_ })
    [System.Array]::Sort($sortedKeys, [System.StringComparer]::Ordinal)
    $fs = [System.IO.File]::Open($DestinationPath, [System.IO.FileMode]::Create, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
    try {
        $archive = [System.IO.Compression.ZipArchive]::new($fs, [System.IO.Compression.ZipArchiveMode]::Create, $false)
        try {
            foreach ($entryName in $sortedKeys) {
                $srcFile = [string]$EntryMap[$entryName]
                $bytes = [System.IO.File]::ReadAllBytes($srcFile)
                $entry = $archive.CreateEntry($entryName, [System.IO.Compression.CompressionLevel]::Optimal)
                $entry.LastWriteTime = $fixedZipUtc
                $entryStream = $entry.Open()
                try {
                    $entryStream.Write($bytes, 0, $bytes.Length)
                } finally {
                    $entryStream.Dispose()
                }
            }
        } finally {
            $archive.Dispose()
        }
    } finally {
        $fs.Dispose()
    }
}

function Assert-ZipAllowlist {
    param(
        [Parameter(Mandatory = $true)][string]$ZipPath,
        [Parameter(Mandatory = $true)][string[]]$ExpectedEntries
    )

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [System.IO.Compression.ZipFile]::OpenRead($ZipPath)
    try {
        [string[]]$actual = @($archive.Entries | ForEach-Object { [string]$_.FullName })
    } finally {
        $archive.Dispose()
    }
    [System.Array]::Sort($actual, [System.StringComparer]::Ordinal)

    [string[]]$expected = @($ExpectedEntries | ForEach-Object { [string]$_ })
    [System.Array]::Sort($expected, [System.StringComparer]::Ordinal)
    if ($actual.Count -ne $expected.Count) {
        throw "Zip '$ZipPath' entry count mismatch: expected $($expected.Count) ($($expected -join ', ')), got $($actual.Count) ($($actual -join ', '))."
    }
    for ($i = 0; $i -lt $expected.Count; $i++) {
        if ($actual[$i] -cne $expected[$i]) {
            throw "Zip '$ZipPath' entry mismatch at index ${i}: expected '$($expected[$i])', got '$($actual[$i])'."
        }
    }
}

$resolvedZips = @()

if ($null -ne $ZipPaths -and $ZipPaths.Count -gt 0) {
    if ($PackageOnly) {
        throw "-ZipPaths cannot be combined with -PackageOnly."
    }
    foreach ($zp in $ZipPaths) {
        $full = [System.IO.Path]::GetFullPath($zp)
        if (-not (Test-Path -LiteralPath $full -PathType Leaf)) {
            throw "Pre-built zip not found: '$full'"
        }
        $resolvedZips += $full
    }
    $zipNames = @($resolvedZips | ForEach-Object { [System.IO.Path]::GetFileName($_) } | Sort-Object -CaseSensitive)
    $expectedZipNames = @($modZipName, $blenderZipName | Sort-Object -CaseSensitive)
    if (($zipNames -join "|") -cne ($expectedZipNames -join "|")) {
        throw "Pre-built zip names ($($zipNames -join ', ')) must match expected dual release archives ($($expectedZipNames -join ', '))."
    }
} else {
    # 2. Build and test .NET solution
    Write-Host "Building InspectExport.sln (Release)..."
    & dotnet build $slnPath -c Release --no-incremental -p:DebugType=none -p:DebugSymbols=false -p:SPTPath=

    if (-not $SkipTests) {
        Write-Host "Running unit tests..."
        & dotnet test $slnPath -c Release --no-build -p:SPTPath=
    }

    # 3. Verify compiled plugin payload and package SPT 5.0 mod zip
    $pluginBinDir = [System.IO.Path]::Combine($repoRoot, "src", "InspectExport.Plugin", "bin", "Release")
    $pluginDllPath = [System.IO.Path]::Combine($pluginBinDir, "InspectExport.Plugin.dll")
    $verInfo = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($pluginDllPath)
    $escapedProdVer = [regex]::Escape($version)
    if (-not ($verInfo.ProductVersion -and $verInfo.ProductVersion -match "^$escapedProdVer(\+|$)")) {
        throw "Compiled InspectExport.Plugin.dll ProductVersion '$($verInfo.ProductVersion)' does not match '$version'."
    }

    $modPayload = [ordered]@{
        "BepInEx/plugins/InspectExport/InspectExport.Core.dll"   = [System.IO.Path]::Combine($pluginBinDir, "InspectExport.Core.dll")
        "BepInEx/plugins/InspectExport/InspectExport.Plugin.dll" = $pluginDllPath
        "BepInEx/plugins/InspectExport/LICENSE"                  = $rootLicensePath
        "BepInEx/plugins/InspectExport/SharpGLTF.Core.dll"       = [System.IO.Path]::Combine($pluginBinDir, "SharpGLTF.Core.dll")
        "BepInEx/plugins/InspectExport/SharpGLTF.Runtime.dll"    = [System.IO.Path]::Combine($pluginBinDir, "SharpGLTF.Runtime.dll")
        "BepInEx/plugins/InspectExport/SharpGLTF.Toolkit.dll"    = [System.IO.Path]::Combine($pluginBinDir, "SharpGLTF.Toolkit.dll")
    }
    foreach ($kv in $modPayload.GetEnumerator()) {
        if (-not (Test-Path -LiteralPath $kv.Value -PathType Leaf)) {
            throw "Missing SPT mod payload file for '$($kv.Key)': '$($kv.Value)'"
        }
    }

    $modZipPath = [System.IO.Path]::Combine($distDir, $modZipName)
    New-DeterministicZip -DestinationPath $modZipPath -EntryMap $modPayload
    Assert-ZipAllowlist -ZipPath $modZipPath -ExpectedEntries @($modPayload.Keys)

    # 4. Package companion Blender extension zip (explicit allowlist matching `blender --command extension build`)
    $expectedBlenderFiles = @(
        "LICENSE",
        "__init__.py",
        "blender_manifest.toml",
        "importer.py",
        "inspection.py",
        "lookdev.py",
        "metadata.py",
        "sockets.py",
        "ui.py"
    )
    $actualBlenderFiles = @(Get-ChildItem -LiteralPath $blenderDir -File | ForEach-Object { $_.Name })
    [System.Array]::Sort($actualBlenderFiles, [System.StringComparer]::Ordinal)
    [string[]]$expectedBlenderSorted = @($expectedBlenderFiles)
    [System.Array]::Sort($expectedBlenderSorted, [System.StringComparer]::Ordinal)
    if (($actualBlenderFiles -join "|") -cne ($expectedBlenderSorted -join "|")) {
        throw "Unexpected files in '$blenderDir'. Expected: $($expectedBlenderSorted -join ', '); actual: $($actualBlenderFiles -join ', ')."
    }

    $blenderPayload = [ordered]@{}
    foreach ($name in $expectedBlenderSorted) {
        $blenderPayload[$name] = [System.IO.Path]::Combine($blenderDir, $name)
    }

    $blenderZipPath = [System.IO.Path]::Combine($distDir, $blenderZipName)
    New-DeterministicZip -DestinationPath $blenderZipPath -EntryMap $blenderPayload
    Assert-ZipAllowlist -ZipPath $blenderZipPath -ExpectedEntries $expectedBlenderSorted

    $resolvedZips = @($modZipPath, $blenderZipPath)
    foreach ($z in $resolvedZips) {
        $sha = (Get-FileHash -LiteralPath $z -Algorithm SHA256).Hash.ToLowerInvariant()
        Write-Host "Packaged $([System.IO.Path]::GetFileName($z)) | SHA256: $sha"
    }
}

if ($PackageOnly) {
    Write-Host "PackageOnly complete for v$version."
    exit 0
}

# 5. Publish dual GitHub Release via gh CLI
$releaseTag = if ([string]::IsNullOrWhiteSpace($TagName)) { "v$version" } else { $TagName.Trim() }
$releaseTitle = "Inspect Export v$version (SPT 5.0 + Blender 4.2+/5.3+)"

$notesBody = @"
### Which File Do I Download?

| File | What It Is | Where It Goes |
| :--- | :--- | :--- |
| ``$modZipName`` | SPT 5.0 Client Mod (MIT) | Extract into your SPT 5.0 root folder (``BepInEx\plugins\InspectExport\``). |
| ``$blenderZipName`` | Companion Blender 4.2+ / 5.3+ Plugin/Extension (GPL-3.0-or-later) | Install in Blender via Edit -> Preferences -> Get Extensions -> Install from Disk... (do **not** extract into SPT). |

---

$changelogSection

### Good to Know
- Exports capture the 3D preview on the main thread and finish texture encoding and `.glb` writing in the background; you can close the Inspect window right after starting and wait for the completion notification.
- Exported texture resolution follows your in-game Texture Quality setting. Set Texture Quality to High for full-resolution exports.
"@

$tempNotes = [System.IO.Path]::Combine([System.IO.Path]::GetTempPath(), "inspect_export_release_$([Guid]::NewGuid().ToString('N')).md")
try {
    [System.IO.File]::WriteAllText($tempNotes, ($notesBody -replace "`r`n", "`n") + "`n", $utf8NoBom)

    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    $PSNativeCommandUseErrorActionPreference = $false
    try {
        & gh release view $releaseTag *> $null
        $exists = ($LASTEXITCODE -eq 0)
    } finally {
        $ErrorActionPreference = $prevEap
        $PSNativeCommandUseErrorActionPreference = $true
    }

    if ($exists) {
        if (-not $Overwrite) {
            throw "GitHub Release '$releaseTag' already exists. Pass -Overwrite to replace assets and notes."
        }
        Write-Host "Updating existing GitHub Release '$releaseTag'..."
        & gh release edit $releaseTag --title $releaseTitle --notes-file $tempNotes
        & gh release upload $releaseTag @resolvedZips --clobber
    } else {
        Write-Host "Creating dual GitHub Release '$releaseTag'..."
        $createArgs = @("release", "create", $releaseTag) + $resolvedZips + @("--title", $releaseTitle, "--notes-file", $tempNotes)
        if (-not [string]::IsNullOrWhiteSpace($env:GITHUB_SHA)) {
            $createArgs += @("--target", $env:GITHUB_SHA)
        }
        & gh @createArgs
    }
    Write-Host "Published dual GitHub Release '$releaseTag' with $($resolvedZips.Count) archives."
} finally {
    if (Test-Path -LiteralPath $tempNotes) {
        Remove-Item -LiteralPath $tempNotes -Force -ErrorAction SilentlyContinue
    }
}
