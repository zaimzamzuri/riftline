# Builds the release files into dist\: Riftline-windows.zip (Riftline.exe,
# wintun.dll and their licences), relay.py, the two installers, and SHA256SUMS.
# Run windows\build.bat first. Usage: powershell -File install\package.ps1 [-Version 1.0.0]
param([string]$Version = '')
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$root = Split-Path -Parent $PSScriptRoot
$dist = Join-Path $root 'dist'
$stage = Join-Path $dist 'stage'
if (Test-Path $dist) { Remove-Item $dist -Recurse -Force }
New-Item -ItemType Directory -Path $stage | Out-Null

# Wintun, from the WireGuard project's own download page, pinned to one build.
$wintunUrl = 'https://www.wintun.net/builds/wintun-0.14.1.zip'
$wintunSha = '07c256185d6ee3652e09fa55c0b673e2624b565e02c4b9091c79ca7d2f24ef51'
$wz = Join-Path $dist 'wintun.zip'
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
Invoke-WebRequest -UseBasicParsing -Uri $wintunUrl -OutFile $wz
if ((Get-FileHash $wz -Algorithm SHA256).Hash.ToLower() -ne $wintunSha) { throw 'wintun-0.14.1.zip has the wrong SHA-256' }
Expand-Archive $wz (Join-Path $dist 'wintun') -Force
Copy-Item (Join-Path $dist 'wintun\wintun\bin\amd64\wintun.dll') $stage
Copy-Item (Join-Path $dist 'wintun\wintun\LICENSE.txt') (Join-Path $stage 'wintun-LICENSE.txt')

$exe = Join-Path $root 'windows\Riftline.exe'
if (-not (Test-Path $exe)) { throw 'windows\Riftline.exe is missing: run windows\build.bat first' }
if ($Version -and (Get-Item $exe).VersionInfo.ProductVersion -notlike "$Version*") { throw "Riftline.exe isn't version $Version" }
Copy-Item $exe $stage
Copy-Item (Join-Path $root 'LICENSE') (Join-Path $stage 'LICENSE.txt')
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath (Join-Path $dist 'Riftline-windows.zip')

Copy-Item (Join-Path $root 'relay\relay.py') $dist
Copy-Item (Join-Path $root 'install\relay.sh') (Join-Path $dist 'install-relay.sh')
Copy-Item (Join-Path $root 'install\windows.ps1') (Join-Path $dist 'install-windows.ps1')
Remove-Item $stage, $wz, (Join-Path $dist 'wintun') -Recurse -Force

$lines = Get-ChildItem $dist -File | Sort-Object Name | ForEach-Object { "$((Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLower())  $($_.Name)" }
[IO.File]::WriteAllText((Join-Path $dist 'SHA256SUMS'), (($lines -join "`n") + "`n"))
Get-Content (Join-Path $dist 'SHA256SUMS')
