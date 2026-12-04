# Builds bin\TDPal.exe with the C# compiler that ships with Windows (.NET Framework 4.8). No downloads needed.
# The version comes from the VERSION file unless -Version is given (the release workflow passes the tag).
param([string]$Version)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
if (-not $Version) { $Version = (Get-Content (Join-Path $root 'VERSION') -TotalCount 1).Trim() }
$Version = $Version.TrimStart('v')
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "Version must look like 1.2.3, got '$Version'" }

$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$out = Join-Path $root 'bin'
$obj = Join-Path $root 'obj'
New-Item -ItemType Directory -Force $out, $obj | Out-Null

# Version and product details, written fresh on every build.
$info = Join-Path $obj 'VersionInfo.g.cs'
@"
using System.Reflection;
[assembly: AssemblyTitle("TDPal")]
[assembly: AssemblyProduct("TDPal")]
[assembly: AssemblyDescription("Quick settings for the Acer Predator Atlas 8")]
[assembly: AssemblyCopyright("Copyright (C) 2026 regresscheck. GPL-3.0-or-later.")]
[assembly: AssemblyVersion("$Version.0")]
[assembly: AssemblyFileVersion("$Version.0")]
[assembly: AssemblyInformationalVersion("$Version")]
"@ | Set-Content -Encoding UTF8 $info

$sources = @(Get-ChildItem (Join-Path $root 'src') -Filter *.cs | ForEach-Object FullName) + $info
& $csc /nologo /target:winexe /optimize+ /platform:x64 /codepage:65001 `
    "/out:$out\TDPal.exe" "/win32manifest:$root\src\app.manifest" "/win32icon:$root\src\TDPal.ico" `
    /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll `
    /r:System.Management.dll /r:System.ServiceProcess.dll `
    $sources
if ($LASTEXITCODE -ne 0) { throw "Build failed ($LASTEXITCODE)" }
"Built $out\TDPal.exe $Version"
