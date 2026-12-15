# Run once in elevated, 64-bit PowerShell from the built application directory (the Setup.exe installer runs it too).
# -Uninstall removes the registration and every installed copy of the source DLL.
#Requires -RunAsAdministrator
param([switch]$Uninstall)
$ErrorActionPreference = 'Stop'
if (![Environment]::Is64BitProcess) { throw 'Use 64-bit PowerShell.' }
$root = Join-Path $env:ProgramFiles 'Android USB Camera'
$directory = Join-Path $root 'MediaSource'
$classKey = 'HKLM:\SOFTWARE\Classes\CLSID\{CE5284AF-13F1-45AC-B1BD-57883B5CED8A}'
if ($Uninstall) {
    if (Get-Process AndroidCamera -ErrorAction SilentlyContinue) { throw 'Exit AndroidCamera.exe first.' }
    if (Test-Path $classKey) { Remove-Item -LiteralPath $classKey -Recurse }
    if (Test-Path $directory) {
        foreach ($dll in Get-ChildItem -LiteralPath $directory -Filter 'AndroidCameraSource-*.dll' -File) {
            try { Remove-Item -LiteralPath $dll.FullName }
            catch { throw "Windows Camera Frame Server still holds $($dll.Name). Close camera apps, run 'Restart-Service FrameServer -Force' or restart Windows, then run -Uninstall again." }
        }
        if (!(Get-ChildItem -LiteralPath $directory -Force)) { Remove-Item -LiteralPath $directory }
    }
    if ((Test-Path $root) -and !(Get-ChildItem -LiteralPath $root -Force)) { Remove-Item -LiteralPath $root }
    Write-Output 'Unregistered the Android USB Camera source.'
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
# Copies left by earlier builds: delete the ones Frame Server no longer holds; -Uninstall removes the rest.
foreach ($old in Get-ChildItem -LiteralPath $directory -Filter 'AndroidCameraSource-*.dll' -File) {
    if ($old.FullName -ne $destination) { try { Remove-Item -LiteralPath $old.FullName } catch { Write-Output "Still in use, kept: $($old.Name)" } }
}
