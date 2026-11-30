# Riftline for Windows, in one line (in PowerShell):
#
#   irm https://zaimzamzuri.github.io/riftline/win | iex
#
# Installs the latest Riftline to Program Files (Windows asks for permission
# once: Riftline reroutes games, which needs administrator rights, so it lives
# where only administrators can change it), checks the download against the
# release's SHA256SUMS, adds it to the Start menu and to Settings > Apps (to
# remove it), and opens it. Run it again to update.
param(
  [string]$From = '',     # a folder with Riftline-windows.zip and SHA256SUMS, to test a build before release
  [switch]$NoLaunch,      # don't open Riftline afterwards
  [switch]$Uninstall,     # remove Riftline (Settings > Apps does the same)
  [switch]$Relaunched,    # set when this script started itself as administrator
  [switch]$TestRelaunch   # tests: go through the permission step even when already administrator
)

& {
  $ErrorActionPreference = 'Stop'
  $ProgressPreference = 'SilentlyContinue' # Windows PowerShell 5.1 downloads slowly while drawing a progress bar
  [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
  $Url = 'https://zaimzamzuri.github.io/riftline/win'
  $Repo = 'zaimzamzuri/riftline'
  $Dir = Join-Path $env:ProgramFiles 'Riftline'
  $Shortcut = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\Riftline.lnk'
  $Key = 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\Riftline'
  if ($env:RIFTLINE_NO_LAUNCH -eq '1') { $NoLaunch = $true }
  if ($From) { $From = (Resolve-Path $From).Path } # the administrator window starts in another folder

  function Say([string]$t) { Write-Host "==> $t" -ForegroundColor Cyan }
  function Ok([string]$t) { Write-Host "    + $t" -ForegroundColor Green }

  $me = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
  $admin = $me.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
  if (-not [Environment]::Is64BitOperatingSystem) { Write-Host 'Riftline needs 64-bit Windows 10 or 11.' -ForegroundColor Red; return }

  # ------------------------------------------------------------ permission
  if (-not $admin -or ($TestRelaunch -and -not $Relaunched)) {
    Say 'Windows will ask for permission. Riftline installs to Program Files and needs administrator rights to reroute games.'
    $opts = @('-Relaunched')
    if ($From) { $opts += "-From '$($From -replace "'", "''")'" }
    if ($NoLaunch) { $opts += '-NoLaunch' }
    if ($Uninstall) { $opts += '-Uninstall' }
    if ($PSCommandPath) { $src = "& '$($PSCommandPath -replace "'", "''")'" }
    else { $src = "& ([scriptblock]::Create((Invoke-RestMethod '$Url')))" }
    $cmd = "$src $($opts -join ' ')"
    $enc = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($cmd))
    try {
      $p = Start-Process powershell.exe -Verb RunAs -Wait -PassThru -ArgumentList '-NoProfile', '-ExecutionPolicy', 'Bypass', '-EncodedCommand', $enc
    } catch {
      Write-Host 'Riftline: permission wasn''t given, so nothing changed.' -ForegroundColor Yellow
      return
    }
    if ($p.ExitCode -eq 0) {
      if ($Uninstall) { Ok 'Riftline is removed.' } else { Ok "Riftline is installed. Find it in the Start menu; it's open now$(if ($NoLaunch) { ' (or not: -NoLaunch)' })." }
    } else {
      Write-Host 'Riftline: the install window stopped with an error (shown there).' -ForegroundColor Red
    }
    return
  }

  # From here on: administrator. A window this script opened stays open on an error, so it can be read.
  try {
    if (Get-Process -Name Riftline -ErrorAction SilentlyContinue) {
      throw 'Riftline is open. Close it (its window, then the tray icon if any) and run this again.'
    }

    # ---------------------------------------------------------- uninstall
    if ($Uninstall) {
      Say 'Removing Riftline'
      Remove-Item $Shortcut -Force -ErrorAction SilentlyContinue
      Remove-Item $Key -Recurse -Force -ErrorAction SilentlyContinue
      Set-Location $env:SystemRoot
      if (Test-Path $Dir) { Remove-Item $Dir -Recurse -Force }
      Ok 'Removed. Your relays and settings stay in %APPDATA%\Riftline, in case you come back; delete that folder to forget them.'
      return
    }

    # ---------------------------------------------------------- download and check
    Say 'Installing Riftline'
    $tmp = Join-Path ([IO.Path]::GetTempPath()) ("riftline-" + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $tmp | Out-Null
    try {
      foreach ($f in 'Riftline-windows.zip', 'SHA256SUMS') {
        if ($From) { Copy-Item (Join-Path $From $f) $tmp }
        else { Invoke-WebRequest -UseBasicParsing -Uri "https://github.com/$Repo/releases/latest/download/$f" -OutFile (Join-Path $tmp $f) }
      }
      $want = (Get-Content (Join-Path $tmp 'SHA256SUMS') | Where-Object { $_ -match '^([0-9a-f]{64})\s+\*?Riftline-windows\.zip$' } | ForEach-Object { $Matches[1] }) | Select-Object -First 1
      $got = (Get-FileHash (Join-Path $tmp 'Riftline-windows.zip') -Algorithm SHA256).Hash.ToLower()
      if (-not $want -or $want -ne $got) { throw 'the download doesn''t match the release''s SHA256SUMS, so nothing was installed.' }
      Ok 'Downloaded, and checked against SHA256SUMS'
      Expand-Archive -Path (Join-Path $tmp 'Riftline-windows.zip') -DestinationPath (Join-Path $tmp 'x') -Force
      foreach ($f in 'Riftline.exe', 'wintun.dll') {
        if (-not (Test-Path (Join-Path $tmp "x\$f"))) { throw "the download has no $f" }
      }

      # ------------------------------------------------------- install
      New-Item -ItemType Directory -Path $Dir -Force | Out-Null
      Copy-Item (Join-Path $tmp 'x\*') $Dir -Recurse -Force
      $exe = Join-Path $Dir 'Riftline.exe'
      $version = (Get-Item $exe).VersionInfo.ProductVersion
      Ok "Riftline $version in $Dir"

      $ws = New-Object -ComObject WScript.Shell
      $lnk = $ws.CreateShortcut($Shortcut)
      $lnk.TargetPath = $exe
      $lnk.WorkingDirectory = $Dir
      $lnk.Description = 'Riftline: lower ping, on a route you choose'
      $lnk.Save()
      Ok 'Added to the Start menu'

      $un = Join-Path $Dir 'uninstall.ps1'
      Set-Content -Path $un -Encoding UTF8 -Value @"
# Removes Riftline (Settings > Apps runs this). Your relays stay in %APPDATA%\Riftline.
`$ErrorActionPreference = 'SilentlyContinue'
`$me = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not `$me.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
  Start-Process powershell.exe -Verb RunAs -WindowStyle Hidden -ArgumentList '-NoProfile -ExecutionPolicy Bypass -File "$un"'
  exit
}
Add-Type -AssemblyName System.Windows.Forms
if (Get-Process -Name Riftline) { [void][Windows.Forms.MessageBox]::Show('Close Riftline first, then remove it again.', 'Riftline'); exit 1 }
Remove-Item '$Shortcut' -Force
Remove-Item '$Key' -Recurse -Force
Set-Location `$env:SystemRoot
Remove-Item '$Dir' -Recurse -Force
if (-not `$env:RIFTLINE_QUIET) { [void][Windows.Forms.MessageBox]::Show('Riftline is removed. Your relays stay in %APPDATA%\Riftline, in case you come back.', 'Riftline') }
"@
      New-Item -Path $Key -Force | Out-Null
      $size = [int]((Get-ChildItem $Dir -Recurse | Measure-Object Length -Sum).Sum / 1024)
      $vals = @{
        DisplayName = 'Riftline'; DisplayVersion = $version; Publisher = 'Riftline (open source)'
        DisplayIcon = $exe; InstallLocation = $Dir; URLInfoAbout = "https://github.com/$Repo"; HelpLink = "https://github.com/$Repo"
        UninstallString = "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$un`""
      }
      foreach ($k in $vals.Keys) { New-ItemProperty -Path $Key -Name $k -Value $vals[$k] -PropertyType String -Force | Out-Null }
      foreach ($k in 'NoModify', 'NoRepair') { New-ItemProperty -Path $Key -Name $k -Value 1 -PropertyType DWord -Force | Out-Null }
      New-ItemProperty -Path $Key -Name EstimatedSize -Value $size -PropertyType DWord -Force | Out-Null
      Ok 'Added to Settings > Apps, to remove it later'
    } finally {
      Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
    }

    if (-not $NoLaunch) {
      Start-Process -FilePath $exe -WorkingDirectory $Dir
      Ok 'Opened Riftline'
    }
    Write-Host ''
    Write-Host '  Next: add a relay (a server near your game''s servers). In Riftline, click'
    Write-Host '  "How to get a free relay", or on a Linux server run:'
    Write-Host '    curl -fsSL https://zaimzamzuri.github.io/riftline/relay | sudo bash'
  } catch {
    Write-Host "Riftline: $($_.Exception.Message)" -ForegroundColor Red
    if ($Relaunched) { Read-Host 'Press Enter to close this window' | Out-Null }
    if ($Relaunched -or $PSCommandPath) { $global:LASTEXITCODE = 1; throw }
  }
}
