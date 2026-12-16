# Updates the static release metadata (data-rel="...") in the gh-pages index.html
# so visitors without JavaScript (or when api.github.com is rate-limited) see the latest release.
# Leaves screenshots, prose, CSS and latest.js untouched; preserves UTF-8 (no BOM) and LF line endings.
# Usage:
#   .\scripts\update-gh-pages.ps1 -IndexPath gh-pages\index.html -Version 0.8.0 -SetupSizeBytes 64565850 [-Tag v0.8.0] [-ReleaseDate 2026-12-16T11:01:48Z] [-Repository jf3tt/android-camera] [-DryRun]
param(
    [Parameter(Mandatory)][string]$IndexPath,
    [Parameter(Mandatory)][string]$Version,
    [string]$Tag = "",
    [Parameter(Mandatory)][ValidateRange(1, [long]::MaxValue)][long]$SetupSizeBytes,
    [string]$ReleaseDate = "",
    [string]$Repository = "jf3tt/android-camera",
    [switch]$DryRun
)
$ErrorActionPreference = "Stop"

if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$') {
    throw "Version '$Version' is not a valid semver string (expected X.Y.Z or X.Y.Z-prerelease)."
}
if (!$Tag) { $Tag = "v$Version" }
if ($Tag -notmatch '^v\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$') {
    throw "Tag '$Tag' is not a valid release tag (expected vX.Y.Z)."
}
if ($Repository -notmatch '^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$') {
    throw "Repository '$Repository' must be in owner/name format."
}
if (!(Test-Path $IndexPath)) {
    throw "Index file not found: $IndexPath"
}

$resolvedPath = (Resolve-Path $IndexPath).Path
$parsedDate = if ($ReleaseDate) {
    [DateTimeOffset]::Parse($ReleaseDate, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::AssumeUniversal)
} else {
    [DateTimeOffset]::UtcNow
}

$enGb = [Globalization.CultureInfo]::GetCultureInfo("en-GB")
$dateText = $parsedDate.UtcDateTime.ToString("d MMMM yyyy", $enGb)
$sizeMb = [int][Math]::Round($SetupSizeBytes / 1048576.0, [MidpointRounding]::AwayFromZero)
$sizeText = "$sizeMb MB"
$setupFile = "AndroidCamera-$Version-win-x64-setup.exe"
$setupUrl = "https://github.com/$Repository/releases/download/$Tag/$setupFile"
$shaUrl = "$setupUrl.sha256"
$pageUrl = "https://github.com/$Repository/releases/tag/$Tag"

function Set-DataRelText([string]$Html, [string]$Key, [string]$Value) {
    $escapedKey = [regex]::Escape($Key)
    $pattern = "(<(?<tag>[a-zA-Z][a-zA-Z0-9]*)\b[^>]*\bdata-rel=`"$escapedKey`"[^>]*>)([^<]*)(</\k<tag>>)"
    $state = @{ Count = 0 }
    $result = [regex]::Replace($Html, $pattern, [Text.RegularExpressions.MatchEvaluator]{
        param($m)
        $state.Count++
        return $m.Groups[1].Value + $Value + $m.Groups[3].Value
    })
    if ($state.Count -eq 0) {
        throw "No element found with data-rel=`"$Key`" in $resolvedPath"
    }
    return $result
}

function Set-DataRelHref([string]$Html, [string]$Key, [string]$Url) {
    $escapedKey = [regex]::Escape($Key)
    $pattern = "<a\b[^>]*\bdata-rel=`"$escapedKey`"[^>]*>"
    $hrefRegex = New-Object regex '\bhref="[^"]*"'
    $state = @{ Count = 0 }
    $result = [regex]::Replace($Html, $pattern, [Text.RegularExpressions.MatchEvaluator]{
        param($m)
        $hrefState = @{ Matched = $false }
        $updatedTag = $hrefRegex.Replace($m.Value, [Text.RegularExpressions.MatchEvaluator]{
            param($hm)
            $hrefState.Matched = $true
            return 'href="' + $Url + '"'
        }, 1)
        if (-not $hrefState.Matched) {
            throw "Anchor with data-rel=`"$Key`" has no href attribute in $resolvedPath"
        }
        $state.Count++
        return $updatedTag
    })
    if ($state.Count -eq 0) {
        throw "No <a> element found with data-rel=`"$Key`" in $resolvedPath"
    }
    return $result
}

$utf8NoBom = New-Object Text.UTF8Encoding $false
$original = [IO.File]::ReadAllText($resolvedPath, $utf8NoBom)

$updated = $original
$updated = Set-DataRelText $updated "version" $Version
$updated = Set-DataRelText $updated "date" $dateText
$updated = Set-DataRelText $updated "size" $sizeText
$updated = Set-DataRelText $updated "file" $setupFile
$updated = Set-DataRelHref $updated "setup" $setupUrl
$updated = Set-DataRelHref $updated "page" $pageUrl
$updated = Set-DataRelHref $updated "sha" $shaUrl

$changed = $updated -cne $original
if ($DryRun) {
    Write-Host "Dry run for $resolvedPath ($Tag):"
    Write-Host "  version : $Version"
    Write-Host "  date    : $dateText"
    Write-Host "  size    : $sizeText ($SetupSizeBytes bytes)"
    Write-Host "  file    : $setupFile"
    Write-Host "  setup   : $setupUrl"
    Write-Host "  page    : $pageUrl"
    Write-Host "  sha     : $shaUrl"
    if (-not $changed) {
        Write-Host "Result: no changes needed."
        exit 0
    }
    $oldLines = $original -split "`n"
    $newLines = $updated -split "`n"
    Write-Host "Changed lines:"
    for ($i = 0; $i -lt [Math]::Max($oldLines.Length, $newLines.Length); $i++) {
        $oldLine = if ($i -lt $oldLines.Length) { $oldLines[$i] } else { "" }
        $newLine = if ($i -lt $newLines.Length) { $newLines[$i] } else { "" }
        if ($oldLine -cne $newLine) {
            Write-Host ("  L{0} - {1}" -f ($i + 1), $oldLine.TrimEnd("`r"))
            Write-Host ("  L{0} + {1}" -f ($i + 1), $newLine.TrimEnd("`r"))
        }
    }
    exit 0
}

if (-not $changed) {
    Write-Host "gh-pages metadata already up to date ($Tag): $resolvedPath"
    exit 0
}

[IO.File]::WriteAllText($resolvedPath, $updated, $utf8NoBom)
Write-Host "Updated gh-pages metadata for $Tag ($sizeText, $dateText): $resolvedPath"
