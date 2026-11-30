# Changelog

What changed in each release, newest first.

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
