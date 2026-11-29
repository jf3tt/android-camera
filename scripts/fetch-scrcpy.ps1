# Downloads the official scrcpy Windows build that the program embeds and
# verifies its checksum. Usage: .\scripts\fetch-scrcpy.ps1 [-Destination path]
param([string]$Destination = (Join-Path $PSScriptRoot "..\scrcpy.zip"))
$ErrorActionPreference = "Stop"

$Version = "5.0.1"
$Sha256 = "B12A2C4EE8BE317422451FC7DCF8EE20A71B5EA7EF9AD73DDD825A25316227A5"
$Url = "https://github.com/Genymobile/scrcpy/releases/download/v$Version/scrcpy-win64-v$Version.zip"

if ((Test-Path $Destination) -and (Get-FileHash $Destination -Algorithm SHA256).Hash -eq $Sha256) {
    Write-Host "scrcpy $Version already present: $Destination"
    exit 0
}
$tmp = New-TemporaryFile
try {
    Invoke-WebRequest -Uri $Url -OutFile $tmp -UseBasicParsing
    if ((Get-FileHash $tmp -Algorithm SHA256).Hash -ne $Sha256) { throw "checksum mismatch for $Url" }
    Move-Item -Force $tmp $Destination
    Write-Host "downloaded scrcpy $Version to $Destination"
} finally {
    Remove-Item -ErrorAction SilentlyContinue $tmp
}
