# Changelog

What changed in each release, newest first.

## v1.1.0 (2026-11-30)

**Riftline.exe is one file.** Download it and run it: no zip, nothing to keep beside it.
- `wintun.dll` (Wintun 0.14.1, amd64, pinned and checked) now travels inside `Riftline.exe`. The first time Riftline turns on, it writes it to `C:\Program Files\Riftline`, where only administrators can change it, checks its SHA-256, and loads it from there before anything else can load a `wintun.dll`. (Riftline runs as administrator, so a copy anyone could swap would be a way in.)
- Releases carry `Riftline.exe` itself instead of `Riftline-windows.zip`. The one-line installer installs the exe the same way, after checking it against `SHA256SUMS`.
- `build.bat` fetches and checks Wintun by itself (`windows/get-wintun.ps1`); the unit tests check the copy inside the exe, and CI has the exe set it up and load it, as administrator.
- **A new website for players**: a big download button, a route monitor (an illustration of what Riftline shows), three steps to lower ping, the shortcut map, the loadout, Riftline next to paid boosters, spawning a free relay, safety and questions from the lobby.
- `THIRD_PARTY_NOTICES.md` carries Wintun's licence.

## v1.0.0 (2026-11-30)

The first release, as Riftline. It was built as "Game Route" and renamed before going public.

**Riftline for Windows**
- Finds the game's server from Windows' network event log, routes only the game servers' address ranges through a Wintun adapter, times the normal path and each relay path every few seconds, and sends new matches the fastest way. It says plainly when no path helps.
- Relays are added from a relay code, `rift1:HOST:PORT:KEY`. Codes from when it was Game Route (`gr1:`, as Project OWN 0.15.0 prints them) still work, and its settings carry over.
- VALORANT built in, with Riot Direct's address ranges from RIPEstat; more games can be added.
- Optional: every packet twice, for lossy connections.
- A new icon: a bright rift across a deep indigo tile.
- **One-line install**: `irm https://zaimzamzuri.github.io/riftline/win | iex` installs to Program Files after checking the release's SHA256SUMS, adds it to the Start menu and to Settings > Apps, and opens it.

**The relay**
- One standard-library Python file. It serves only apps that send its key, carries each session to one game server, refuses private addresses and ports below 1024, and limits each session to 1,500 packets and 1 MB a second.
- `--public-ip` asks a STUN server for the server's public address, with no web service involved.
- **One-line install**: `curl -fsSL https://zaimzamzuri.github.io/riftline/relay | sudo bash` sets it up as a locked-down systemd service with its own key, opens ufw, firewalld or the image's iptables rules, and prints the relay code. `riftline-relay` shows the code again, updates, changes the key or uninstalls.

**Tested**
- In CI on every change: the app's unit tests, the Windows installer (install, the permission step, update, a tampered download refused, removal), the relay's protocol test with the newest Python and Python 3.7, and the relay installer.
- The relay installer on fresh Debian 12, Debian 13, Ubuntu 22.04 (ufw on) and Ubuntu 24.04 (Oracle Cloud's iptables rules).
- Not yet: a whole match through a relay across the internet.
