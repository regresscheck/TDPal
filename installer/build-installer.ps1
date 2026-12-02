# Builds the app, then installer\Output\TDPal-<version>-setup.exe and its SHA-256 checksum file.
# Needs Inno Setup 6 (ISCC.exe); pass -Iscc if it is not in a standard location.
param([string]$Version, [string]$Iscc)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
if (-not $Version) { $Version = (Get-Content (Join-Path $root 'VERSION') -TotalCount 1).Trim() }
$Version = $Version.TrimStart('v')

& (Join-Path $root 'build.ps1') -Version $Version

if (-not $Iscc) {
    $Iscc = @(
        (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
        (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe'),
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe')
    ) | Where-Object { Test-Path $_ } | Select-Object -First 1
}
if (-not $Iscc) { throw 'Inno Setup 6 not found. Install it (winget install JRSoftware.InnoSetup) or pass -Iscc.' }

& $Iscc /Qp "/DAppVersion=$Version" (Join-Path $PSScriptRoot 'TDPal.iss')
if ($LASTEXITCODE -ne 0) { throw "ISCC failed ($LASTEXITCODE)" }

$setup = Join-Path $PSScriptRoot "Output\TDPal-$Version-setup.exe"
$hash = (Get-FileHash $setup -Algorithm SHA256).Hash.ToLowerInvariant()
"$hash  TDPal-$Version-setup.exe" | Set-Content -Encoding ascii "$setup.sha256"
"Built $setup"
"SHA-256 $hash"
