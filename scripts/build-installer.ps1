# Builds artifacts\AndroidCamera-<version>-win-x64-setup.exe (Inno Setup 6) and its .sha256 file.
# Usage: .\scripts\build-installer.ps1 [-Version 1.2.3] [-SkipPublish] [-SignToolCommand '<signtool command>']
#   -Version          defaults to Directory.Build.props; the release workflow passes the tag's.
#   -SkipPublish      reuse artifacts\publish from an earlier scripts\publish.ps1 run (the workflow does this).
#   -SignToolCommand  optional code signing of Setup.exe and the uninstaller, for example
#                     'signtool.exe sign /fd sha256 /tr http://timestamp.digicert.com /td sha256 /a $f'
#                     ($f is replaced by Inno Setup with the file to sign). Not used today.
#   -InnoSetupDir     folder with ISCC.exe when it is not found automatically.
# Without Inno Setup, scripts\install-inno-setup.ps1 installs it for the current user (no administrator rights).
param(
    [string]$Version = "",
    [switch]$SkipPublish,
    [string]$SignToolCommand = "",
    [string]$InnoSetupDir = ""
)
$ErrorActionPreference = "Stop"
$root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
if (!$Version) { $Version = ([xml](Get-Content (Join-Path $root "Directory.Build.props"))).Project.PropertyGroup.Version }
$publish = Join-Path $root "artifacts\publish"

if (!$SkipPublish) {
    & (Join-Path $PSScriptRoot "publish.ps1") -Version $Version
}
foreach ($f in "AndroidCamera.exe", "AndroidCameraSource.dll", "install-virtual-camera.ps1") {
    if (!(Test-Path (Join-Path $publish $f))) { throw "$f is missing from $publish; run scripts\publish.ps1 first" }
}

$iscc = if ($InnoSetupDir) { Join-Path $InnoSetupDir "ISCC.exe" } else { & (Join-Path $PSScriptRoot "install-inno-setup.ps1") | Select-Object -Last 1 }
if (!(Test-Path $iscc)) { throw "ISCC.exe not found: $iscc" }
Write-Host "Using $iscc"   # installer\AndroidCamera.iss itself checks for Inno Setup 6.7+

$out = Join-Path $root "artifacts"
$name = "AndroidCamera-$Version-win-x64-setup.exe"
$setup = Join-Path $out $name
if (Test-Path $setup) { Remove-Item $setup }
$isccArgs = @("/Qp", "/DAppVersion=$Version", "/DPublishDir=$publish", "/DOutputDir=$out")
if ($SignToolCommand) { $isccArgs += "/DSign", "/Ssigntool=$SignToolCommand" }
& $iscc @isccArgs (Join-Path $root "installer\AndroidCamera.iss")
if ($LASTEXITCODE -ne 0) { throw "ISCC failed with exit code $LASTEXITCODE" }

$hash = (Get-FileHash $setup -Algorithm SHA256).Hash.ToLowerInvariant()
"$hash  $name" | Set-Content -Encoding ascii "$setup.sha256"
Write-Host ("Installer {0:N0} MB: {1}" -f ((Get-Item $setup).Length / 1MB), $setup)
Write-Host "SHA256 $hash"
