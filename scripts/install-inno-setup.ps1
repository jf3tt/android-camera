# Makes Inno Setup 6.7+ available without administrator rights and prints the path of ISCC.exe.
# Used by scripts\build-installer.ps1 and by the workflows on the self-hosted runner, which runs as a
# limited user: the pinned, checksum-verified installer goes to %LOCALAPPDATA%\Programs\Inno Setup 6 (/CURRENTUSER).
param([string]$Version = "6.7.3",
      [string]$Sha256 = "9c73c3bae7ed48d44112a0f48e66742c00090bdb5bef71d9d3c056c66e97b732")
$ErrorActionPreference = "Stop"

function Find-Iscc {
    $candidates = @()
    $cmd = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($cmd) { $candidates += $cmd.Source }
    $candidates += (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe"),
                   (Join-Path ${env:ProgramFiles(x86)} "Inno Setup 6\ISCC.exe"),
                   (Join-Path $env:ProgramFiles "Inno Setup 6\ISCC.exe")
    foreach ($c in $candidates) {
        # Inno Setup 6.7 brought the windows11 wizard style used by installer\AndroidCamera.iss.
        if ($c -and (Test-Path $c) -and (Test-Path (Join-Path (Split-Path $c) "SetupCustomStyle.e32"))) { return $c }
    }
    return $null
}

$iscc = Find-Iscc
if (!$iscc) {
    $dir = Join-Path ([IO.Path]::GetTempPath()) ("innosetup-" + [guid]::NewGuid())
    New-Item -ItemType Directory $dir | Out-Null
    $exe = Join-Path $dir "innosetup-$Version.exe"
    $url = "https://github.com/jrsoftware/issrc/releases/download/is-$($Version.Replace('.', '_'))/innosetup-$Version.exe"
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    Write-Host "Downloading $url"
    (New-Object Net.WebClient).DownloadFile($url, $exe)
    $actual = (Get-FileHash $exe -Algorithm SHA256).Hash
    if ($actual -ne $Sha256) { throw "innosetup-$Version.exe has SHA256 $actual, expected $Sha256" }
    $p = Start-Process $exe -ArgumentList "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/SP-", "/CURRENTUSER", "/NOICONS", "/LOG=`"$dir\install.log`"" -Wait -PassThru
    if ($p.ExitCode -ne 0) { throw "Inno Setup installer failed with exit code $($p.ExitCode); see $dir\install.log" }
    Remove-Item -Recurse -Force $dir
    $iscc = Find-Iscc
    if (!$iscc) { throw "ISCC.exe not found after installing Inno Setup $Version" }
}
$iscc
