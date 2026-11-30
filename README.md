<p align="center"><img src="site/img/riftline.svg" width="96" height="96" alt=""></p>

<h1 align="center">Riftline</h1>

<p align="center"><b>Lower ping, on a route you own.</b><br>
Riftline sends your game's traffic through a relay you run, on a better path than your internet provider's, and tells you plainly when no path can help.</p>

<p align="center"><a href="https://github.com/zaimzamzuri/riftline/releases/latest/download/Riftline.exe"><b>Download Riftline.exe</b></a> · <a href="https://zaimzamzuri.github.io/riftline/">Website</a> · <a href="#get-a-free-relay">Get a free relay</a> · <a href="relay/README.md">The relay and its protocol</a></p>

---

**On your Windows PC**: download [**Riftline.exe**](https://github.com/zaimzamzuri/riftline/releases/latest/download/Riftline.exe) and run it. It's one file. Or install it with a Start menu entry, in PowerShell:

```powershell
irm https://zaimzamzuri.github.io/riftline/win | iex
```

**On a Linux server** near your game's servers:

```sh
curl -fsSL https://zaimzamzuri.github.io/riftline/relay | sudo bash
```

The server prints a relay code. In Riftline, choose **Add relay** and paste it. That's all.

Free and open source (MIT). No account, no subscription, no telemetry: the only servers in the middle are yours.

## Why

Your ping to a game server depends on the path your internet provider picks, and that path isn't always short: it can cross a congested exchange, take a detour through another country, or hand over to a busy network at peak hours. Paid "game boosters" fix this by sending your game through their servers. Riftline does the same through a server you run, often a free one, and only for the game.

## What it does

- **Finds the game's server by itself.** Windows' own network event log shows which server your game talks to, so nothing hooks into the game.
- **Moves only the game.** The game servers' address ranges go through a small network adapter (Wintun, the WireGuard project's tunnel driver). Your browser, downloads and everything else stay on the normal path.
- **Times every path, every few seconds**: the normal one and one through each of your relays. A new match takes whichever is fastest, and a match in progress keeps its path.
- **Says plainly when nothing helps.** If the normal path is already the best, Riftline says so and stays out of the way. If the game server doesn't answer pings, it says that too.
- **Optional: every packet twice**, on bad Wi-Fi or a lossy line, so a lost packet doesn't become a stutter. The relay passes on each packet once.
- **Games:** VALORANT is built in (Riot Direct's address ranges come from RIPEstat). Add other games from the games list.

## Install

### Windows

**Download and run:** [Riftline.exe](https://github.com/zaimzamzuri/riftline/releases/latest/download/Riftline.exe), one file with nothing to unzip. Windows asks for permission when it starts (rerouting a game needs administrator rights). The first time you turn it on, it writes its network driver, `wintun.dll`, to `C:\Program Files\Riftline`, where only administrators can change it, and checks it against its SHA-256 before loading it.

**Or install it**, with a Start menu entry and an uninstaller, in PowerShell (Start, type PowerShell, Enter):

```powershell
irm https://zaimzamzuri.github.io/riftline/win | iex
```

It downloads the latest release, checks it against the release's `SHA256SUMS`, installs it to `C:\Program Files\Riftline`, adds it to the Start menu and to **Settings > Apps** (to remove it), and opens it. Windows asks for permission once: Riftline reroutes games, which needs administrator rights, so it lives where only administrators can change it. Run the same line again to update.

Windows 10 or 11, 64-bit. Riftline isn't code-signed yet, so Windows SmartScreen may say "Windows protected your PC" about the downloaded exe: choose **More info**, then **Run anyway**. Every release is built by GitHub Actions and comes with a `SHA256SUMS` list, which the one-line installer checks for you.

## Get a free relay

A relay is a small program on a Linux server. Where the server is matters more than how big it is: put it **near the game's servers**, or on the far side of the congestion your provider's path runs into. A relay in the same city as the game's data center usually adds only a millisecond or two, and the path to it is often better than the one your provider picks.

### On any Linux server, in one line

```sh
curl -fsSL https://zaimzamzuri.github.io/riftline/relay | sudo bash
```

It installs everything, opens the server's own firewall, and prints your relay code (`rift1:ADDRESS:29870:KEY`). `sudo riftline-relay code` shows it again later. The details, the commands and the options are in [relay/README.md](relay/README.md).

### A free server

Several clouds have a free tier that's plenty for a relay (it uses about 15 MB of memory). **Oracle Cloud's Always Free** tier has small servers in many regions, such as Singapore, Tokyo, Mumbai, Frankfurt, Ashburn and São Paulo:

1. Create an Always Free instance (Ubuntu) in the region nearest your game's servers.
2. Open the instance's subnet, then its **security list**, and add an ingress rule: source `0.0.0.0/0`, protocol **UDP**, destination port **29870**. (Every cloud has a firewall of its own like this: on AWS it's the security group, on Google Cloud a VPC firewall rule, on Azure the network security group.)
3. Sign in to the server over SSH and run the one line above.

### On a friend's PC

No server? A friend who's closer to the game's servers (or on a better line) can be your relay, right from Riftline on their Windows PC:

1. They open Riftline, click **Share my connection...**, and **Start sharing**. Riftline lets itself in through Windows Firewall (for itself and that one port only), asks their router to forward the port over UPnP, finds their public address and shows a code.
2. They send you the code; you add it with **Add a relay...** like any relay.

If their router doesn't do UPnP, the window says which UDP port to forward to which PC, by hand (Port Forwarding or Virtual Server in the router's settings). If their internet provider shares one public address between many homes (carrier-grade NAT), nobody can reach their PC from outside, and Riftline says so: then you share, or use a server. Sharing stops when they close Riftline, and the firewall rule and router forward go with it.

On Mac or Linux, a friend can run [relay.py](relay/README.md) instead (Python 3, nothing to install).

### On Project OWN

On a server with [Project OWN (Open Web Node)](https://github.com/zaimzamzuri/project-own), install **Riftline relay** from the Apps page: no settings, and the panel shows the code.

## Is it safe?

- **For your PC:** Riftline changes only the route of the game servers' address ranges, and only while it's on. It doesn't read or change the game, its files or its memory. Turning it off, or closing it, puts every route back.
- **For your server:** the relay carries packets only for apps that send its key, to public addresses on ports from 1024 up, one game server per session, rate-limited, so it can't be used as an open proxy or to reach anything inside your server's network. It runs as its own user with no privileges. [What it will and won't carry](relay/README.md#what-it-will-and-wont-carry).
- **For your relay code:** anyone with it can use your relay, so give it only to friends. `sudo riftline-relay new-key` cuts everyone off (on a friend's PC, **New code**).
- **For a friend who shares:** the relay inside Riftline is the same one, with the same rules: only Riftline users with the code, only public game servers on ports from 1024 up, nothing on their home network, rate-limited, and only while Riftline is open.
- **For your account:** Riftline works the way other ping tools do, on the network path alone. Each game's rules are its own, though, and no tool can promise what a game's anti-cheat decides.

## How it works

```
             the provider's path, when it's slow
  Your PC ─────────────────────────────────────────▶ Game server
     │                                                    ▲
     │ the game's packets only, with the relay's key       │
     └──────────────▶ Your relay ──────────────────────────┘
                       (near the game's servers)
```

1. Windows' network event log (ETW) shows which remote address the game sends to.
2. Riftline adds routes for the game's address ranges into its Wintun adapter. Packets that arrive there are the game's.
3. For each game server, it times the normal path and each relay path every few seconds (ICMP through the relay; the relay pings the server for the far half).
4. A new connection takes the fastest path, staying on it while it lasts. Through a relay, each packet is wrapped in a 16-byte header and sent to the relay over UDP; the relay sends it on to the game server from its own address, and the replies come back the same way.

The relay is [one Python file](relay/relay.py); the Windows app is [one C# file](windows/Riftline.cs) built with the compiler that ships with Windows.

## Building it yourself

```bat
windows\build.bat
powershell -File windows\tests.ps1 windows\Riftline.exe
powershell -File install\package.ps1
```

`build.bat` uses the C# compiler in .NET Framework 4, which every Windows 10 and 11 has: no SDK or Visual Studio needed. It fetches `wintun.dll` 0.14.1 (amd64) from [wintun.net](https://www.wintun.net) once, checks its SHA-256, and builds it into `Riftline.exe`.

## What's been tested

- **The Windows app:** its unit tests (the `wintun.dll` inside it, the relay code, the wire format, packet de-duplication, address ranges, path statistics and the path chooser, and VALORANT's address ranges from RIPEstat), on every change in CI.
- **The Windows installer:** installing to Program Files, the permission step, an update, a tampered download refused, and removal from Settings > Apps, on every change in CI. CI also has `Riftline.exe` write its `wintun.dll` to Program Files and load it, as administrator.
- **The relay:** its protocol test (refusals, real traffic to Google's STUN server and back, packets sent twice arriving once, strangers kept out, pings), with the newest Python and with Python 3.7.
- **The relay installer:** on fresh Debian 12, Debian 13, Ubuntu 22.04 (with ufw on) and Ubuntu 24.04 (with Oracle Cloud's firewall rules), and on every change in CI. As the Project OWN app, on all four and on a real 1 GB Oracle Cloud server.

**Not yet tested:** a whole match played through a relay across the internet. Riftline 1.0 is a beta; if you try it, an issue saying how it went (game, region, ping before and after) helps a lot.

## Changelog and licence

What changed in each release is in [CHANGELOG.md](CHANGELOG.md). Riftline is under the [MIT License](LICENSE). The `wintun.dll` inside it is WireGuard LLC's, under its own licence: see [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
