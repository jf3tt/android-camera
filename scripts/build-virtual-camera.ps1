param([Parameter(Mandatory)][string]$WilInclude)
$ErrorActionPreference = 'Stop'
$locator = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$msbuild = & $locator -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -find 'MSBuild\Current\Bin\MSBuild.exe' | Select-Object -First 1
if (!$msbuild) { throw 'Install the Visual Studio x64 C++ build tools and Windows 11 SDK.' }
& $msbuild "$PSScriptRoot\..\src\AndroidCamera.VirtualCamera\AndroidCameraSource.vcxproj" /nologo /v:minimal /p:Configuration=Release /p:Platform=x64 "/p:WilInclude=$WilInclude"
exit $LASTEXITCODE
