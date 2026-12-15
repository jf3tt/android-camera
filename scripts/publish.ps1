# Builds the self-contained x64 app into artifacts\publish and zips it.
# Usage: .\scripts\publish.ps1 [-Configuration Release]
param([string]$Configuration = "Release")
$ErrorActionPreference = "Stop"
$root = Resolve-Path (Join-Path $PSScriptRoot "..")
& (Join-Path $PSScriptRoot "fetch-scrcpy.ps1")   # embedded in the build; checksum-verified
$out = Join-Path $root "artifacts\publish"
if (Test-Path $out) { Remove-Item -Recurse -Force $out }
dotnet publish (Join-Path $root "src\AndroidCamera.App") -c $Configuration -r win-x64 -o $out
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }
Copy-Item (Join-Path $root "README.md") $out
$zip = Join-Path $root "artifacts\AndroidCamera-win-x64.zip"
if (Test-Path $zip) { Remove-Item $zip }
Compress-Archive -Path (Join-Path $out "*") -DestinationPath $zip
Write-Host ("Published {0:N0} MB in {1} files; zip {2:N0} MB: {3}" -f ((Get-ChildItem $out -Recurse -File | Measure-Object Length -Sum).Sum / 1MB), (Get-ChildItem $out -Recurse -File).Count, ((Get-Item $zip).Length / 1MB), $zip)
