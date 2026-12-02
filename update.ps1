# Developer helper: rebuilds TDPal from this folder and restarts it. Run as administrator (the running instance is elevated).
# The new instance re-applies the active profile, so fan and TDP state are restored after the restart.
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$exe = Join-Path $root 'bin\TDPal.exe'
# Ask the running copy to exit normally first (fans to Auto, Quiet's limits and the FPS cap restored).
if (Test-Path $exe) { Start-Process $exe -ArgumentList '--exit' -Wait }
# Stop anything left so two copies never run at once.
Get-Process TDPal -ErrorAction SilentlyContinue | ForEach-Object { $_.Kill(); $_.WaitForExit(5000) | Out-Null }
& (Join-Path $root 'build.ps1')
# Launch through Explorer so the app is not a child of whatever ran this script (a terminal or tool host
# that closes would otherwise take the app with it). Windows asks for administrator rights again.
Start-Process explorer.exe -ArgumentList ('"' + $exe + '"')
