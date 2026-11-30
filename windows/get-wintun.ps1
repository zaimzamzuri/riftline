# Fetches wintun.dll (amd64) and its licence from wintun.net, pinned to
# Wintun 0.14.1 and checked against its SHA-256, for build.bat to build into
# Riftline.exe. Wintun's licence allows shipping it alongside software that
# uses it only through its API, as Riftline does.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
$here = $PSScriptRoot
$zipSha = '07c256185d6ee3652e09fa55c0b673e2624b565e02c4b9091c79ca7d2f24ef51'
$dllSha = 'e5da8447dc2c320edc0fc52fa01885c103de8c118481f683643cacc3220dafce'
$tmp = Join-Path ([IO.Path]::GetTempPath()) ('wintun-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tmp | Out-Null
try {
  $zip = Join-Path $tmp 'wintun.zip'
  Invoke-WebRequest -UseBasicParsing -Uri 'https://www.wintun.net/builds/wintun-0.14.1.zip' -OutFile $zip
  if ((Get-FileHash $zip -Algorithm SHA256).Hash.ToLower() -ne $zipSha) { throw 'wintun-0.14.1.zip has the wrong SHA-256' }
  Expand-Archive $zip $tmp -Force
  $dll = Join-Path $tmp 'wintun\bin\amd64\wintun.dll'
  if ((Get-FileHash $dll -Algorithm SHA256).Hash.ToLower() -ne $dllSha) { throw 'wintun.dll has the wrong SHA-256' }
  Copy-Item $dll (Join-Path $here 'wintun.dll') -Force
  Copy-Item (Join-Path $tmp 'wintun\LICENSE.txt') (Join-Path $here 'wintun-LICENSE.txt') -Force
  'Fetched wintun.dll 0.14.1 (amd64), checked.'
} finally {
  Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
}
