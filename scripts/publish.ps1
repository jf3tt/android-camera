# Builds the self-contained x64 app into artifacts\publish and zips it.
# Usage: .\scripts\publish.ps1 [-Configuration Release] [-Version 1.2.3]
# Without -Version the version comes from Directory.Build.props; the release workflow passes the tag's.
param([string]$Configuration = "Release", [string]$Version = "")
$ErrorActionPreference = "Stop"
$root = Resolve-Path (Join-Path $PSScriptRoot "..")
& (Join-Path $PSScriptRoot "fetch-scrcpy.ps1")   # embedded in the build; checksum-verified
$out = Join-Path $root "artifacts\publish"
if (Test-Path $out) { Remove-Item -Recurse -Force $out }
if (!$Version) { $Version = ([xml](Get-Content (Join-Path $root "Directory.Build.props"))).Project.PropertyGroup.Version }
dotnet publish (Join-Path $root "src\AndroidCamera.App") -c $Configuration -r win-x64 -o $out "-p:Version=$Version"
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }
Copy-Item (Join-Path $root "README.md") $out
Copy-Item (Join-Path $root "LICENSE") (Join-Path $out "LICENSE.txt")
Copy-Item (Join-Path $root "THIRD-PARTY-NOTICES.md") $out
# Third-party licences of the bundled scrcpy (embedded in the exe), softcam filter and icon.
$licenses = Join-Path $out "licenses"
New-Item -ItemType Directory -Force $licenses | Out-Null
Copy-Item (Join-Path $root "third_party\softcam\LICENSE.txt") (Join-Path $licenses "softcam-LICENSE.txt")
Copy-Item (Join-Path $root "assets\icons\Font-Awesome-LICENSE.txt") (Join-Path $licenses "Font-Awesome-LICENSE.txt")
Add-Type -AssemblyName System.IO.Compression.FileSystem
$scrcpy = [IO.Compression.ZipFile]::OpenRead((Join-Path $root "scrcpy.zip"))
try {
    $entry = $scrcpy.Entries | Where-Object { $_.Name -eq "LICENSE.txt" } | Select-Object -First 1
    [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $licenses "scrcpy-LICENSE.txt"), $true)
} finally { $scrcpy.Dispose() }
$zip = Join-Path $root "artifacts\AndroidCamera-$Version-win-x64.zip"
if (Test-Path $zip) { Remove-Item $zip }
# Entry names use "/" so the archive also extracts correctly outside Windows PowerShell 5.1.
$archive = [IO.Compression.ZipFile]::Open($zip, [IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($file in Get-ChildItem $out -Recurse -File) {
        $name = $file.FullName.Substring($out.Length + 1).Replace("\", "/")
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $file.FullName, $name, [IO.Compression.CompressionLevel]::Optimal) | Out-Null
    }
} finally { $archive.Dispose() }
$hash = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
"$hash  $(Split-Path $zip -Leaf)" | Set-Content -Encoding ascii "$zip.sha256"
Write-Host ("Published {0:N0} MB in {1} files; zip {2:N0} MB: {3}" -f ((Get-ChildItem $out -Recurse -File | Measure-Object Length -Sum).Sum / 1MB), (Get-ChildItem $out -Recurse -File).Count, ((Get-Item $zip).Length / 1MB), $zip)
Write-Host "SHA256 $hash"
