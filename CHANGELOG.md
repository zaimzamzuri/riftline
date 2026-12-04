# Changelog

What changed in each release, newest first.

## Unreleased

- **Licence: GNU AGPL-3.0** instead of MIT. Riftline and its relay stay open source: anyone who shares a changed version, or runs one as a service for others, must share its source too. Releases up to 1.2.1 remain under MIT.

## v1.2.1 (2026-12-01)

- **A new icon**, "Warp": on a night tile, a faint wireframe globe and a tunnel of cyan rings closing in on a bright core, with your route leaving amber (the detour) and diving straight in. It's in the app, the taskbar, Explorer, the website and the browser tab. Under 24 pixels the globe's fine lines are left out so it stays clear.

## v1.2.0 (2026-11-30)

**Share my connection: a friend's PC can be your relay.** No server needed.
- **Share my connection...** in Riftline for Windows runs the Riftline relay inside the app, speaking exactly what `relay.py` speaks, with the same rules: only clients with the key, only public game servers on ports from 1024 up, nothing on the home network, one game server per session and two paths at most, rate-limited, idle sessions closed after two minutes.
- It adds a Windows Firewall rule for Riftline and that one UDP port (before listening, so Windows doesn't ask), asks the router to forward the port over UPnP (on every network adapter with a gateway, as WSL and Hyper-V add virtual ones), and finds the public address over STUN. If the router won't, it says which port to forward to which PC; if the provider uses carrier-grade NAT, it says friends can't reach this PC at all.
- It shows the code to send (`rift1:ADDRESS:PORT:KEY`), with Copy and **New code** (which cuts off the old one), and who's playing through it. Closing Riftline stops sharing and removes the firewall rule and the router forward.
- The unit tests start the built-in relay and speak to it as a friend's Riftline would: a wrong key, a home-network address and a port below 1024 are refused, and a real request to a public UDP server goes through it and back.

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
