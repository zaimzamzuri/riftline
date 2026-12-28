<picture>
  <source media="(prefers-color-scheme: dark)" srcset=".github/readme/hero-dark.svg">
  <img src=".github/readme/hero-light.svg" width="830" alt="Riftline. Lower your ping. Skip the scenic route. Price: free. Account: none. A departure board of the paths to a VALORANT server, an example: the normal path, via Hong Kong, 92 ms, on standby; the Singapore relay, in the same city as the server, 14 ms, boarding. Riftline says: faster through Singapore relay, about 78 ms less; new matches go through Singapore relay. Above the board, a transit line from Kuala Lumpur (you) to Singapore (the game server and your relay): the provider's amber detour through Hong Kong, and the short cyan route straight across.">
</picture>

<p align="center"><b>Riftline</b> times every route to your game's server, live,<br>and puts only your game on the fastest one, through a relay you run.<br>Free for Windows 10 and 11, with VALORANT built in. No account, no subscription, no telemetry.</p>

<p align="center">
  <a href="https://github.com/zaimzamzuri/riftline/releases/latest/download/Riftline.exe"><b>Download Riftline.exe</b></a> ·
  <a href="https://zaimzamzuri.my/riftline/">Website</a> ·
  <a href="#get-a-free-relay">Get a free relay</a> ·
  <a href="CHANGELOG.md">What's new</a>
</p>

<p align="center">
  <a href="https://github.com/zaimzamzuri/riftline/releases/latest"><img src="https://raw.githubusercontent.com/zaimzamzuri/zaimzamzuri/badges/riftline.svg" alt="Latest release"></a>
  <img src="https://img.shields.io/badge/Windows-10%20%C2%B7%2011-0a1120" alt="Windows 10 and 11">
  <a href="LICENSE"><img src="https://img.shields.io/badge/licence-AGPL--3.0-f6a623" alt="AGPL-3.0 licence"></a>
</p>

<!-- why: made by readme-art/usp/readme.py -->
<p align="center"><a href="https://zaimzamzuri.my/riftline/#only-the-game"><picture><source media="(prefers-color-scheme: dark)" srcset=".github/readme/why-1-dark.svg"><img src=".github/readme/why-1-light.svg" width="268" alt="Only the game takes the fast road. Your browser and your downloads stay where they were."></picture></a> <a href="https://zaimzamzuri.my/riftline/#on-a-friends-pc"><picture><source media="(prefers-color-scheme: dark)" srcset=".github/readme/why-2-dark.svg"><img src=".github/readme/why-2-light.svg" width="268" alt="A friend's PC can be your relay. No server? They press Start sharing and send you a code."></picture></a> <a href="https://zaimzamzuri.my/riftline/#check"><picture><source media="(prefers-color-scheme: dark)" srcset=".github/readme/why-3-dark.svg"><img src=".github/readme/why-3-light.svg" width="268" alt="It checks your home first. Router, Wi-Fi and what else is using the line, in about 3 seconds."></picture></a></p>
<!-- /why -->

## Two lines, then play

<picture>
  <source media="(prefers-color-scheme: dark)" srcset=".github/readme/steps-dark.svg">
  <img src=".github/readme/steps-light.svg" width="830" alt="Two lines, then play. Station 1, on your PC: download Riftline.exe and run it; one file, nothing to unzip. Station 2, a relay near the game: one line on any Linux server, a free one is plenty; it prints a relay code. The end of the line, play: Add relay, paste the code; each new match takes the fastest route.">
</picture>

**1. On your Windows PC**: download [**Riftline.exe**](https://github.com/zaimzamzuri/riftline/releases/latest/download/Riftline.exe) and run it. One file, nothing to unzip. Or install it with a Start menu entry, in PowerShell:

```powershell
irm https://zaimzamzuri.my/riftline/win | iex
```

**2. A relay near the game's servers**: on any Linux server (a free one is plenty), in one line. It prints a relay code.

```sh
curl -fsSL https://zaimzamzuri.my/riftline/relay | sudo bash
```

**3. Play**: in Riftline, **Add relay**, paste the code. Riftline times every route every few seconds and puts each new match on the fastest one.

No server? [A friend's PC can be your relay](#on-a-friends-pc), straight from Riftline.

## Your provider takes the scenic route

Your ping depends on the path your internet provider picks, and it isn't always short: it can cross a congested exchange, take a detour through another country, or hand over to a busy network at peak hours. Paid "game boosters" fix that by sending your game through their servers. **Riftline does the same through a server you run**, often a free one, and only for the game.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset=".github/readme/detours-dark.svg">
  <img src=".github/readme/detours-light.svg" width="830" alt="Four paths from your PC to a game server, each with a packet racing along it. A congested exchange: your packets queue where networks meet. A detour abroad: a server next door, reached through another country. A busy network at peak hours: fine at noon, spiky at nine. Through your relay: the short way, for the game only, and its packet arrives first.">
</picture>

## What you get

| In the app | |
|---|---|
| **Every route, timed live** | Your normal path and one through each of your relays, every few seconds. A new match takes the fastest; a match in progress keeps its path. |
| **Only the game moves** | The game servers' address ranges go through a small network adapter (Wintun, from WireGuard). Your browser, downloads and everything else stay where they were. |
| **It finds the server itself** | Windows' own network event log shows which server your game talks to. Nothing hooks into the game, its files or its memory. |
| **Check my connection** | Lag that starts at home can't be fixed by any path, so Riftline checks your router, your Wi-Fi and what else is using the connection, in about 3 seconds. |
| **Honest numbers** | When your normal path is already the best, Riftline says so and stays out of the way. No fake "boost". |
| **Every packet twice** | Optional, for bad Wi-Fi or a lossy line: a lost packet no longer becomes a stutter. |
| **Games** | VALORANT is built in (Riot Direct's address ranges, from RIPEstat). Add other UDP games from the games list. |

## Small enough to forget it's there

<picture>
  <source media="(prefers-color-scheme: dark)" srcset=".github/readme/stats-dark.svg">
  <img src=".github/readme/stats-light.svg" width="830" alt="Split-flap numbers. 1 file on your PC: Riftline.exe, with its network driver inside. 1 Python file on the server: standard library only, Python 3.7 or newer. 14 MB of memory, about, for a relay; its service caps it at 128 MB. 1 to 2 ms added, usually, by a relay in the same city as the game's data center. 0 other apps rerouted: only the game's address ranges go through. 0 SDKs to build it: the C# compiler that ships with Windows does it.">
</picture>

One file on your PC and one Python file on the server, with nothing in the middle but machines you chose. A relay uses about 14 MB of memory (its service caps it at 128 MB), and in the same city as the game's data center it usually adds a millisecond or two.

## Riftline next to a paid booster

A subscription booster sends your game through its servers; Riftline sends it through yours. Here is the honest difference, including the part where they win.

| | Riftline | A typical subscription booster |
|---|---|---|
| Price | **Free** | Monthly subscription |
| Whose servers | **Yours**, often a free one | Theirs |
| Account | **None** | Required |
| Source code | **Open, AGPL-3.0** | Closed |
| Locations | Wherever you run a relay | Many, ready-made |
| Setup | Two lines, once | Sign in and go |

## Get a free relay

A relay is a small program (about 14 MB of memory) on a Linux server. **Where** it is matters more than how big: put it near the game's servers, or on the far side of the congestion your provider's path runs into. A relay in the same city as the game's data center usually adds only a millisecond or two.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset=".github/readme/relay-terminal-dark.svg">
  <img src=".github/readme/relay-terminal-light.svg" width="830" alt="An example run of the relay's one-line installer on a server called singapore. The command: curl -fsSL https://zaimzamzuri.my/riftline/relay | sudo bash. It prints: Installing the Riftline relay; Python 3.12.3; Relay 1.0.0 (checked against SHA256SUMS); Made a key; Running as a service, as the unprivileged user riftline-relay; Opened UDP 29870 in iptables (kept after a restart). Then: Your relay code: rift1:203.0.113.7:29870:Xq3vR0b_7tNw2kLdA9pYfE1s.">
</picture>

**A free server.** Oracle Cloud's Always Free tier has small servers in many regions (Singapore, Tokyo, Mumbai, Frankfurt, Ashburn, São Paulo and more):

1. Create an Always Free instance (Ubuntu) in the region nearest your game's servers.
2. In its subnet's **security list**, add an ingress rule: source `0.0.0.0/0`, **UDP**, port **29870**. (Every cloud has a firewall like this: a security group on AWS, a VPC firewall rule on Google Cloud, a network security group on Azure.)
3. SSH in and run the one line above. `sudo riftline-relay code` shows the code again later.

<p>What the installer locks down, the five commands that look after a relay, its options and its protocol: <a href="relay/README.md">the relay's own README</a>.</p>

### On a friend's PC

A friend closer to the game's servers (or on a better line) can be your relay, from Riftline on their Windows PC: **Share my connection...**, **Start sharing**, and they send you the code. Riftline lets itself through Windows Firewall for that one port, asks their router to forward it over UPnP, and finds their public address. If the router won't, it says which port to forward by hand; if their provider shares one address between many homes (carrier-grade NAT), it says so. Sharing stops when they close Riftline, and the firewall rule and forward go with it.

On Mac or Linux, a friend can run [relay.py](relay/README.md) instead (Python 3, nothing to install). On a [Project OWN (Open Web Node)](https://github.com/zaimzamzuri/project-own) server, it's **Riftline relay** on the Apps page.

## Five stations from your PC to the server

<picture>
  <source media="(prefers-color-scheme: dark)" srcset=".github/readme/stations-dark.svg">
  <img src=".github/readme/stations-light.svg" width="830" alt="Five stations from your PC to the server. 1, Detect: Windows' own network log shows which server your game talks to. 2, Route: only the game's address ranges go into Riftline's adapter. 3, Time: each path to that server, timed every few seconds. 4, Choose: a new match takes the fastest path and keeps it. 5, Carry: through a relay, a 16-byte header, over UDP.">
</picture>

No hooks into the game and no magic: a log Windows already keeps, a network driver from the WireGuard project, and a 16-byte header anyone can read.

<details>
<summary><b>How it works</b></summary>

<br>

```
             the provider's path, when it's slow
  Your PC ─────────────────────────────────────────▶ Game server
     │                                                    ▲
     │ the game's packets only, with the relay's key       │
     └──────────────▶ Your relay ──────────────────────────┘
                       (near the game's servers)
```

1. Windows' network event log (ETW) shows which remote address the game sends to.
2. Riftline routes the game's address ranges into its Wintun adapter, so the packets that arrive there are the game's.
3. For each game server, it times the normal path and each relay path every few seconds (ICMP through the relay; the relay pings the server for the far half).
4. A new connection takes the fastest path and keeps it while it lasts. Through a relay, each packet gets a 16-byte header and goes to the relay over UDP; the relay sends it on from its own address, and replies come back the same way.

The relay is [one Python file](relay/relay.py); the Windows app is [one C# file](windows/Riftline.cs), built with the compiler that ships with Windows.

</details>

## See it work on the website

<a href="https://zaimzamzuri.my/riftline/"><picture><source media="(prefers-color-scheme: dark)" srcset="site/img/readme-dark.webp"><img src="site/img/readme-light.webp" width="830" alt="Riftline's website: Lower your ping. Skip the scenic route. Its route monitor shows a player in Kuala Lumpur whose provider sends VALORANT traffic for Singapore via Hong Kong, and the short cyan route through a relay in Singapore instead."></picture></a>

The [website](https://zaimzamzuri.my/riftline/) runs Riftline's own path chooser on a departure board, rule for rule: change the numbers and watch what it picks. It also has working demos of **Check my connection**, of sharing through different kinds of router, and of the relay's rules: try to misuse one and see its real refusals.

## Safety, builds and tests

<details>
<summary><b>Is it safe?</b></summary>

<br>

- **Your PC:** Riftline changes only the route of the game servers' address ranges, and only while it's on. It never reads or changes the game. Turning it off, or closing it, puts every route back.
- **Your server:** the relay carries packets only for apps that send its key, only to public addresses on ports from 1024 up, one game server per session, rate-limited, so it can't be used as an open proxy or to reach anything inside your network. It runs as its own user with no privileges. [What it will and won't carry](relay/README.md#what-it-will-and-wont-carry).
- **Your relay code:** anyone with it can use your relay, so give it only to friends. `sudo riftline-relay new-key` cuts everyone off (on a friend's PC, **New code**).
- **A friend who shares:** the relay inside Riftline keeps the same rules, and nothing on their home network is reachable through it.
- **Your account:** Riftline works on the network path alone, as other ping tools do. Each game's rules are its own, though, and no tool can promise what an anti-cheat decides.

</details>

<details>
<summary><b>Windows says "Windows protected your PC"</b></summary>

<br>

Riftline isn't code-signed yet, so SmartScreen doesn't recognise it: choose **More info**, then **Run anyway**. Every release is built by GitHub Actions and comes with a `SHA256SUMS` list, which the PowerShell installer checks for you. Riftline asks for administrator rights because seeing which server your game talks to, and adding the adapter that carries its traffic, both need them; its network driver, `wintun.dll`, is written to `C:\Program Files\Riftline` (where only administrators can change it) and checked against its SHA-256 before it's loaded.

</details>

<details>
<summary><b>Build it yourself</b></summary>

<br>

```bat
windows\build.bat
powershell -File windows\tests.ps1 windows\Riftline.exe
powershell -File install\package.ps1
```

`build.bat` uses the C# compiler in .NET Framework 4, which every Windows 10 and 11 has: no SDK or Visual Studio. It fetches `wintun.dll` 0.14.1 (amd64) from [wintun.net](https://www.wintun.net) once, checks its SHA-256, and builds it into `Riftline.exe`.

</details>

<details>
<summary><b>What's been tested</b></summary>

<br>

- **The Windows app:** its unit tests (the `wintun.dll` inside it, relay codes, the wire format, packet de-duplication, address ranges, path statistics and the path chooser, VALORANT's ranges from RIPEstat, and the built-in relay spoken to as a friend's Riftline would), on every change in CI.
- **The Windows installer:** installing to Program Files, the permission step, an update, a tampered download refused, and removal from Settings > Apps, on every change in CI, as administrator.
- **The relay:** its protocol test (refusals, real traffic to Google's STUN server and back, packets sent twice arriving once, strangers kept out), with the newest Python and with Python 3.7.
- **The relay installer:** on fresh Debian 12 and 13 and Ubuntu 22.04 and 24.04, on every change in CI, and as the Project OWN app on a real 1 GB Oracle Cloud server.

**Not yet tested:** a whole match played through a relay across the internet. Riftline is a beta: if you try it, an [issue](https://github.com/zaimzamzuri/riftline/issues) with your game, region and ping before and after helps a lot.

</details>

## Changelog and licence

What changed in each release: [CHANGELOG.md](CHANGELOG.md). Riftline is under the [GNU AGPL-3.0](LICENSE): use it, change it and share it, and if you share a changed version or run one as a service for others, its source must be open too. Releases up to 1.2.1 were MIT. The `wintun.dll` inside it is WireGuard LLC's, under its own licence: see [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
