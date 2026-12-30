#Requires -Version 7.0
param(
    [Parameter(Mandatory = $true)][string]$ReleaseTag,
    [Parameter(Mandatory = $true)][string]$Repository,
    [AllowEmptyString()][string]$Analysis = "",
    [Parameter(Mandatory = $true)][string]$AssetDir
)
$ErrorActionPreference = "Stop"

if ($ReleaseTag -notmatch '^v?\d+\.\d+\.\d+$') {
    throw "Invalid release tag format '$ReleaseTag'."
}
if ([string]::IsNullOrWhiteSpace($Analysis)) {
    throw "VirusTotal scan produced empty analysis output for release '$ReleaseTag'."
}
if (-not (Test-Path -LiteralPath $AssetDir -PathType Container)) {
    throw "Asset directory not found: '$AssetDir'"
}

$analysisByFile = @{}
foreach ($entry in ($Analysis -split ",")) {
    $parts = $entry -split "=", 2
    if ($parts.Count -eq 2 -and -not [string]::IsNullOrWhiteSpace($parts[0]) -and -not [string]::IsNullOrWhiteSpace($parts[1])) {
        $fileName = [System.IO.Path]::GetFileName($parts[0].Trim())
        $url = $parts[1].Trim()
        if (-not [string]::IsNullOrWhiteSpace($fileName)) {
            $analysisByFile[$fileName] = $url
        }
    }
}

if ($analysisByFile.Count -eq 0) {
    throw "VirusTotal analysis output for '$ReleaseTag' contained no valid file=url entries."
}

$zipFiles = @(Get-ChildItem -LiteralPath $AssetDir -Filter "*.zip" -File | Sort-Object -Property Name -CaseSensitive)
if ($zipFiles.Count -eq 0) {
    throw "No .zip files found in '$AssetDir' to compute canonical VirusTotal file links."
}

$rows = @()
foreach ($zip in $zipFiles) {
    if (-not $analysisByFile.ContainsKey($zip.Name)) {
        throw "VirusTotal analysis output is missing expected zip asset '$($zip.Name)'."
    }
    $roleLabel = if ($zip.Name -match 'blender') {
        "Blender Extension"
    } elseif ($zip.Name -match 'spt') {
        "SPT 5.0 Mod"
    } else {
        "Release Archive"
    }
    $sha256 = (Get-FileHash -LiteralPath $zip.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    $canonicalUrl = "https://www.virustotal.com/gui/file/$sha256"
    $analysisUrl = $analysisByFile[$zip.Name]
    $rows += "  * $roleLabel (``$($zip.Name)``): [VirusTotal File Report]($canonicalUrl) | [Scan Analysis]($analysisUrl) (``sha256:$sha256``)"
}

$currentBody = & gh @("release", "view", $ReleaseTag, "--repo", $Repository, "--json", "body", "--jq", ".body")
if ($LASTEXITCODE -ne 0) {
    throw "Failed to read release body for '$ReleaseTag' in '$Repository' (exit $LASTEXITCODE)."
}

$bodyText = ((@($currentBody) -join "`n") -replace "`r`n", "`n")
$cleanBody = [regex]::Replace($bodyText, '(?s)\r?\n*🛡\uFE0F? \[VirusTotal GitHub Action\].*$', '').TrimEnd()
$vtSection = "`n`n🛡 [VirusTotal GitHub Action](https://github.com/crazy-max/ghaction-virustotal) analysis:`n" + ($rows -join "`n")
$updatedBody = $cleanBody + $vtSection + "`n"

$tempBody = [System.IO.Path]::Combine([System.IO.Path]::GetTempPath(), "inspect_export_vt_notes_$([Guid]::NewGuid().ToString('N')).md")
try {
    [System.IO.File]::WriteAllText($tempBody, $updatedBody, [System.Text.UTF8Encoding]::new($false))
    & gh @("release", "edit", $ReleaseTag, "--repo", $Repository, "--notes-file", $tempBody)
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to update release body for '$ReleaseTag' in '$Repository' (exit $LASTEXITCODE)."
    }
    Write-Host "Updated VirusTotal links on release '$ReleaseTag' ($($rows.Count) zip assets)."
} finally {
    if (Test-Path -LiteralPath $tempBody) {
        Remove-Item -LiteralPath $tempBody -Force -ErrorAction SilentlyContinue
    }
}
