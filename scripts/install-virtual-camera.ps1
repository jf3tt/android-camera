# Run once in elevated, 64-bit PowerShell from the built application directory.
#Requires -RunAsAdministrator
param([switch]$Uninstall)
$ErrorActionPreference = 'Stop'
if (![Environment]::Is64BitProcess) { throw 'Use 64-bit PowerShell.' }
$directory = Join-Path $env:ProgramFiles 'Android USB Camera\MediaSource'
$classKey = 'HKLM:\SOFTWARE\Classes\CLSID\{CE5284AF-13F1-45AC-B1BD-57883B5CED8A}'
if ($Uninstall) {
    if (Test-Path $classKey) { Remove-Item -LiteralPath $classKey -Recurse }
    if (Test-Path $directory) {
        Get-ChildItem -LiteralPath $directory -Filter 'AndroidCameraSource-*.dll' -File | Remove-Item
    }
    return
}
$source = Join-Path $PSScriptRoot 'AndroidCameraSource.dll'
$hash = (Get-FileHash -LiteralPath $source).Hash
$destination = Join-Path $directory "AndroidCameraSource-$hash.dll"
New-Item -ItemType Directory -Force -Path $directory | Out-Null
if (!(Test-Path -LiteralPath $destination)) { Copy-Item -LiteralPath $source -Destination $destination }
if ((Get-FileHash -LiteralPath $destination).Hash -ne $hash) { throw 'Installed DLL failed verification.' }
$key = New-Item -Path "$classKey\InprocServer32" -Force
$key.SetValue('', $destination)
$key.SetValue('ThreadingModel', 'Both')
Write-Output "Registered $destination"
