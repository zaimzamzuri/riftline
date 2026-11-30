# Builds the release files into dist\: Riftline.exe (one file, with
# wintun.dll inside), relay.py, the two installers, and SHA256SUMS.
# Run windows\build.bat first. Usage: powershell -File install\package.ps1 [-Version 1.1.0]
param([string]$Version = '')
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$dist = Join-Path $root 'dist'
if (Test-Path $dist) { Remove-Item $dist -Recurse -Force }
New-Item -ItemType Directory -Path $dist | Out-Null

$exe = Join-Path $root 'windows\Riftline.exe'
if (-not (Test-Path $exe)) { throw 'windows\Riftline.exe is missing: run windows\build.bat first' }
if ($Version -and (Get-Item $exe).VersionInfo.ProductVersion -notlike "$Version*") { throw "Riftline.exe isn't version $Version" }
Copy-Item $exe $dist
Copy-Item (Join-Path $root 'relay\relay.py') $dist
Copy-Item (Join-Path $root 'install\relay.sh') (Join-Path $dist 'install-relay.sh')
Copy-Item (Join-Path $root 'install\windows.ps1') (Join-Path $dist 'install-windows.ps1')

$lines = Get-ChildItem $dist -File | Sort-Object Name | ForEach-Object { "$((Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLower())  $($_.Name)" }
[IO.File]::WriteAllText((Join-Path $dist 'SHA256SUMS'), (($lines -join "`n") + "`n"))
Get-Content (Join-Path $dist 'SHA256SUMS')
