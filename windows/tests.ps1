# Unit tests for Riftline.exe, without administrator rights: it loads the
# program and calls its parts directly. Usage: powershell -File tests.ps1 Riftline.exe
# (The last two checks ask RIPEstat for Riot Games' address ranges, so they need internet.)
param([string]$exe)
$ErrorActionPreference = 'Stop'
$asm = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($exe))
$bf = [Reflection.BindingFlags]'Public,NonPublic,Static,Instance'
function T([string]$n) { $asm.GetType("Riftline.$n", $true) }
$fails = 0
function Check([string]$name, [bool]$ok, $extra) { if ($ok) { "PASS $name $extra" } else { "FAIL $name $extra"; $script:fails++ } }

# One file: wintun.dll and its licence travel inside Riftline.exe
$wd = T 'WintunDll'
$inside = $wd.GetMethod('Inside', $bf).Invoke($null, @('wintun.dll'))
$want = $wd.GetField('Sha256', $bf).GetValue($null)
Check "wintun.dll is inside, the pinned build" ($null -ne $inside -and $wd.GetMethod('Hash', $bf).Invoke($null, @(,$inside)) -eq $want) $want
Check "with its licence" ($null -ne $wd.GetMethod('Inside', $bf).Invoke($null, @('wintun-LICENSE.txt'))) ''
Check "written to Program Files when needed" ($wd.GetProperty('Dir', $bf).GetValue($null) -eq (Join-Path $env:ProgramFiles 'Riftline')) ''

# Dedup
$d = [Activator]::CreateInstance((T 'Dedup'), $true)
$acc = $d.GetType().GetMethod('Accept', $bf)
$seq = 1,1,3,2,2,3,5000,10,4999,5000
$res = $seq | ForEach-Object { $acc.Invoke($d, @([uint32]$_)) }
Check "dedup" (($res -join ',') -eq 'True,False,True,True,False,False,True,False,True,False') ($res -join ',')

# Prefix merge + contains
$P = T 'Prefix'
$tryParse = $P.GetMethod('TryParse', $bf)
function Pfx([string]$s) { $args2 = @($s, $null); [void]$tryParse.Invoke($null, $args2); $args2[1] }
$list = [Activator]::CreateInstance([Collections.Generic.List``1].MakeGenericType($P))
foreach ($s in '162.249.72.0/24','162.249.72.0/21','162.249.75.0/24','43.229.65.0/24','43.229.64.0/22','10.0.0.0/8') { $list.Add((Pfx $s)) }
$merged = $P.GetMethod('Merge', $bf).Invoke($null, [object[]](,$list))
Check "prefix merge" ((($merged | ForEach-Object { $_.ToString() }) -join ' ') -eq '10.0.0.0/8 162.249.72.0/21 43.229.64.0/22') (($merged | ForEach-Object { $_.ToString() }) -join ' ')
$ip4 = T 'IP4'
$tp = $ip4.GetMethod('TryParse', $bf); $a = @('43.229.65.77', [uint32]0); [void]$tp.Invoke($null, $a)
Check "prefix contains" ((Pfx '43.229.64.0/22').Contains($a[1])) ''
$isPub = $ip4.GetMethod('IsPublic', $bf)
$pubs = '8.8.8.8','192.168.0.1','100.70.1.1','198.18.77.1','172.20.0.1','43.229.65.1','224.0.0.1' | ForEach-Object { $x = @([string]$_, [uint32]0); [void]$tp.Invoke($null, $x); $isPub.Invoke($null, @($x[1])) }
Check "is public" (($pubs -join ',') -eq 'True,False,False,False,False,True,False') ($pubs -join ',')

# checksum: a known IPv4 header (from RFC examples) sums to 0xB861
$hdr = [byte[]](0x45,0x00,0x00,0x73,0x00,0x00,0x40,0x00,0x40,0x11,0x00,0x00,0xc0,0xa8,0x00,0x01,0xc0,0xa8,0x00,0xc7)
$cs = $ip4.GetMethod('Checksum', $bf).Invoke($null, @($hdr, 0, 20, [uint32]0))
Check "ip checksum" ($cs -eq 0xB861) ('{0:X4}' -f $cs)

# wire
$W = T 'Wire'
$b = [byte[]]::new(16)
$W.GetMethod('Header', $bf).Invoke($null, @($b, [byte]4, [uint64]0x1122334455667788, [uint32]0xA0B0C0D))
$pa = @($b, 16, [byte]0, [uint64]0, [uint32]0); $ok = $W.GetMethod('Parse', $bf).Invoke($null, $pa)
Check "wire round trip" ($ok -and $pa[2] -eq 4 -and $pa[3] -eq [uint64]0x1122334455667788 -and $pa[4] -eq 0xA0B0C0D) ''
$t = $W.GetMethod('Target', $bf).Invoke($null, @([byte]1, [uint64]7, [byte]1, 'abcdefgh', [uint32]0x2BE54101, 7123))
Check "wire target" ((($t[16..($t.Length-1)] | ForEach-Object { '{0:x2}' -f $_ }) -join '') -eq '010861626364656667680' + '42be541011bd3') (($t[16..($t.Length-1)] | ForEach-Object { '{0:x2}' -f $_ }) -join '')

# relay code
$RelayT = T 'Relay'
$rp = @('rift1:203.0.113.5:29870:Abc_def-123456', $null); $r = $RelayT.GetMethod('Parse', $bf).Invoke($null, $rp)
Check "relay code" ($r -ne $null -and $r.Host -eq '203.0.113.5' -and $r.Port -eq 29870 -and $r.Key -eq 'Abc_def-123456' -and $r.Code -eq 'rift1:203.0.113.5:29870:Abc_def-123456') ''
$rp3 = @('gr1:relay.example.com:29871:Abc_def-123456', $null); $r3 = $RelayT.GetMethod('Parse', $bf).Invoke($null, $rp3)
Check "older gr1 code (Project OWN 0.15.0)" ($r3 -ne $null -and $r3.Host -eq 'relay.example.com' -and $r3.Port -eq 29871) ''
$rp2 = @('http://nope', $null); $r2 = $RelayT.GetMethod('Parse', $bf).Invoke($null, $rp2)
Check "bad relay code refused" ($r2 -eq $null -and $rp2[1] -like '*rift1:*') $rp2[1]

# game def round trip
$G = T 'GameDef'
$v = $G.GetMethod('Valorant', $bf).Invoke($null, @())
$s = $v.Serialize()
$g2 = $G.GetMethod('Parse', $bf).Invoke($null, @($s))
Check "game round trip" ($g2.Serialize() -eq $s -and $g2.Runs('VALORANT-Win64-Shipping')) $s

# path stats + chooser
$PS = T 'PathStats'
$from = $PS.GetMethod('From', $bf)
function Stats([object[]]$xs) { $l = [System.Collections.Generic.List[System.Nullable[double]]]::new(); foreach ($x in $xs) { if ($x -eq $null) { $l.Add($null) } else { $l.Add([double]$x) } }; $from.Invoke($null, [object[]](,$l)) }
$st = Stats @(40, 50, $null, 44)
Check "stats" ($st.Ping -eq 44 -and $st.Jitter -eq 8 -and $st.Loss -eq 25) ("ping {0} jitter {1} loss {2}" -f $st.Ping, $st.Jitter, $st.Loss)
$RR = T 'RaceResult'; $C = T 'Chooser'
$relayA = [Activator]::CreateInstance($RelayT, $true); $relayA.Name = 'A'
function Race($direct, $via) { $x = [Activator]::CreateInstance($RR, $true); $x.Server = 1; $x.Target = 1; $x.Direct = $direct; if ($via) { $x.Via.Add($relayA, $via) }; $x }
$ch = [Activator]::CreateInstance($C, $true); $feed = $C.GetMethod('Feed', $bf)
$feed.Invoke($ch, @((Race (Stats @(30,30,30)) (Stats @(31,31,31)))))
Check "chooser first race: normal path" ($ch.Current -eq $null -and $ch.Decided) ''
$feed.Invoke($ch, @((Race (Stats @(30,30,30)) (Stats @(20,20,20)))))
Check "chooser waits one race" ($ch.Current -eq $null) ''
$feed.Invoke($ch, @((Race (Stats @(30,30,30)) (Stats @(20,20,20)))))
Check "chooser switches after two" ($ch.Current -eq $relayA) ''
$feed.Invoke($ch, @((Race (Stats @(30,30,30)) $null)))
Check "chooser leaves a dead relay at once" ($ch.Current -eq $null) ''

# Sharing: the relay inside the app, spoken to as a friend's Riftline would.
# It listens on 127.0.0.1 here, so Windows Firewall has nothing to ask.
$SS = T 'ShareServer'
$SS.GetField('Bind', $bf).SetValue($null, [Net.IPAddress]::Loopback)
$srv = [Activator]::CreateInstance($SS, $true)
$key = 'Share_key_0123456789ab'
$sport = 29899
Check "sharing starts" ($SS.GetMethod('Start', $bf).Invoke($srv, @($sport, $key))) $srv.Error
$u = New-Object Net.Sockets.UdpClient(0)
$u.Client.ReceiveTimeout = 4000
$to = New-Object Net.IPEndPoint([Net.IPAddress]::Loopback, $sport)
function Ask([byte[]]$pkt) {
  [void]$u.Send($pkt, $pkt.Length, $to)
  $from = New-Object Net.IPEndPoint([Net.IPAddress]::Any, 0)
  try { $resp = $u.Receive([ref]$from) } catch { return @(0, 'no answer', $null) }
  $pa = @($resp, $resp.Length, [byte]0, [uint64]0, [uint32]0)
  [void]$W.GetMethod('Parse', $bf).Invoke($null, $pa)
  @($pa[2], [Text.Encoding]::ASCII.GetString($resp, 16, $resp.Length - 16), $resp)
}
function OpenTo([string]$k, [uint32]$ip, [int]$p, [uint64]$sid) { Ask ($W.GetMethod('Target', $bf).Invoke($null, @([byte]1, $sid, [byte]0, $k, $ip, $p))) }
function Ip([string]$s) { $x = @($s, [uint32]0); [void]$tp.Invoke($null, $x); $x[1] }
$r = OpenTo 'wrong_key_0123456789' (Ip '8.8.8.8') 3478 1
Check "share: a wrong key is refused" ($r[0] -eq 3 -and $r[1] -eq 'wrong key') $r[1]
$r = OpenTo $key (Ip '192.168.1.10') 5000 2
Check "share: nothing on a home network" ($r[0] -eq 3 -and $r[1] -like '*public*') $r[1]
$r = OpenTo $key (Ip '8.8.8.8') 53 3
Check "share: no ports below 1024" ($r[0] -eq 3 -and $r[1] -like '*below 1024*') $r[1]
# A real round trip: a STUN request to Google, through the relay, answered.
$google = [Net.Dns]::GetHostAddresses('stun.l.google.com') | Where-Object { $_.AddressFamily -eq 'InterNetwork' } | Select-Object -First 1
$gip = $ip4.GetMethod('FromAddress', $bf).Invoke($null, [object[]]@([Net.IPAddress]::Parse($google.ToString())))
$r = OpenTo $key $gip 19302 42
Check "share: a game server is opened" ($r[0] -eq 2) $r[1]
$req = [byte[]]::new(36)
$W.GetMethod('Header', $bf).Invoke($null, @($req, [byte]4, [uint64]42, [uint32]1))
$req[17] = 1; $req[20] = 0x21; $req[21] = 0x12; $req[22] = 0xA4; $req[23] = 0x42
for ($i = 24; $i -lt 36; $i++) { $req[$i] = [byte](Get-Random -Maximum 256) }
$r = Ask $req
Check "share: game traffic goes through and back" ($r[0] -eq 4 -and $r[2].Length -ge 36 -and $r[2][16] -eq 1 -and $r[2][17] -eq 1) ("kind {0}, {1} bytes" -f $r[0], $r[2].Length)
Check "share: it counts its traffic" ($srv.BytesIn -gt 0 -and $srv.BytesOut -gt 0 -and $srv.Sessions -eq 1) ("in {0} out {1}" -f $srv.BytesIn, $srv.BytesOut)
$u.Close()
$srv.Dispose()

# Riot ranges (downloads from RIPEstat into the real settings folder cache)
$ripe = T 'Ripe'
$pr = $ripe.GetMethod('Announced', $bf).Invoke($null, @(6507))
Check "Riot Direct ranges" ($pr.Count -ge 10) ("{0} ranges, e.g. {1}" -f $pr.Count, (($pr | Select-Object -First 4 | ForEach-Object { $_.ToString() }) -join ' '))
$asnArgs = @([uint32]0x2BE54101)
$asn = $ripe.GetMethod('AsnOf', $bf).Invoke($null, $asnArgs)
Check "AS lookup 43.229.65.1" ($asn -eq 6507) "AS$asn"
"fails: $fails"
if ($fails) { exit 1 }


