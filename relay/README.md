<p><a href="../README.md"><img src="../site/img/riftline.svg" width="48" height="48" alt="Riftline"></a></p>

# The Riftline relay

[`relay.py`](relay.py) is the server side of Riftline: one small program in standard-library Python 3.7 or newer, with nothing else to install. It carries a game's UDP packets from Riftline on a player's PC to one game server and the replies back, so the game takes the relay's path instead of the internet provider's.

<p><a href="#running-it">Running it</a> · <a href="#the-relay-code">The relay code</a> · <a href="#what-it-will-and-wont-carry">What it will and won't carry</a> · <a href="#the-protocol">The protocol</a> · <a href="#tests">Tests</a> · <a href="../README.md">Riftline</a> · <a href="https://zaimzamzuri.github.io/riftline/">Website</a></p>

## Running it

The easy way is the one-line installer, on any Linux server with systemd (Debian, Ubuntu, Fedora, Rocky and others):

```sh
curl -fsSL https://zaimzamzuri.github.io/riftline/relay | sudo bash
```

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="../.github/readme/relay-terminal-dark.svg">
  <img src="../.github/readme/relay-terminal-light.svg" width="830" alt="An example run of the one-line installer on a server called singapore. The command: curl -fsSL https://zaimzamzuri.github.io/riftline/relay | sudo bash. It prints: Installing the Riftline relay; Python 3.12.3; Relay 1.0.0 (checked against SHA256SUMS); Made a key; Running as a service, as the unprivileged user riftline-relay; Opened UDP 29870 in iptables (kept after a restart). Then: Your relay code: rift1:203.0.113.7:29870:Xq3vR0b_7tNw2kLdA9pYfE1s.">
</picture>

It installs Python 3 if it's missing, downloads `relay.py` from the latest release and checks it against the release's `SHA256SUMS`, makes a key that only root and the relay can read, runs the relay as the `riftline-relay` service under its own user with no privileges (no capabilities, no new privileges, a read-only system, 128 MB of memory at most), opens UDP 29870 in ufw, firewalld or the server image's iptables rules (as on Oracle Cloud), and prints the relay code. Run it again to update; the key stays.

| Command | What it does |
|---|---|
| `sudo riftline-relay code` | Shows the relay code again |
| `sudo riftline-relay status` / `logs` | The service, and its recent log |
| `sudo riftline-relay update` | Updates to the latest release (the same as running the one line again) |
| `sudo riftline-relay new-key` | Makes a new key: codes given out before stop working |
| `sudo riftline-relay uninstall` | Removes the relay, its key, its user and its firewall rule |

Options for the one line go after `bash -s --`, such as `curl -fsSL https://zaimzamzuri.github.io/riftline/relay | sudo bash -s -- --port 30000`.

On [Project OWN (Open Web Node)](https://github.com/zaimzamzuri/project-own), install **Riftline relay** from the Apps page instead: it runs in Docker, opens the panel's firewall and shows the code there.

By hand, anywhere:

```sh
python3 relay.py --new-key > relay.key
python3 relay.py --key-file relay.key          # listens on UDP 29870
python3 relay.py --public-ip                   # this server's public address, asked over STUN
```

Options: `--port`, `--listen`, `--max-sessions` (64), `--per-client` (8 sessions per player address) and `--idle` (60 seconds before a quiet session closes). The key can also come from the `GR_KEY` environment variable.

## The relay code

Riftline adds a relay from its code: `rift1:HOST:PORT:KEY`, such as `rift1:203.0.113.7:29870:Xq3...`. The host is a name or an IPv4 address; the key is 8 to 64 letters, digits, `-` and `_`. Riftline also reads `gr1:` codes, from when it was called Game Route (Project OWN 0.15.0 prints those).

## What it will and won't carry

The relay is built so that it can't be used as an open proxy:

- It answers only apps that send its key. A wrong key gets a refusal and nothing else.
- Each session carries one game's packets to **one game server** and its replies back, on up to two paths from the player (two internet connections, for a backup path).
- It refuses **private addresses** (nothing inside the server's own network, including the server itself) and **ports below 1024**, so no web, mail or DNS traffic.
- Each session is limited to 1,500 packets and 1 MB a second, plenty for any game. There are at most 64 sessions, 8 from one player address.
- It can measure a path for Riftline: it echoes probe packets back, and pings a game server's public address (up to 10 echoes at a time, at most twice a second for each player) so Riftline can pick the fastest relay.
- It logs when sessions open and close, with the player's address and the game server's. It never logs what's in the packets.

## The protocol

Every packet starts with a 16-byte header: `GR` (from Riftline's working name, Game Route), the protocol version (1), the kind of packet, a 64-bit session number and a 32-bit sequence number, all big-endian.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="../.github/readme/relay-header-dark.svg">
  <img src="../.github/readme/relay-header-light.svg" width="830" alt="The 16-byte header, byte by byte, all big-endian: bytes 0 and 1 are GR (47 52), byte 2 the version (01), byte 3 the kind of packet (04, DATA, both ways), bytes 4 to 11 the 64-bit session number and bytes 12 to 15 the 32-bit sequence number. The kind byte flips through the eight kinds below.">
</picture>

| Kind | Direction | What it is |
|---|---|---|
| 1 `OPEN` | to the relay | Open a session: flags (bit 0: send every reply twice), the key's length and the key, the game server's address (4 or 16 bytes, after its length) and port |
| 2 `OPENED` | from the relay | The session is open |
| 3 `REFUSED` | from the relay | Why not, in plain text: a wrong key, a private address, a low port, too many sessions |
| 4 `DATA` | both ways | One of the game's packets. The relay drops copies of a packet it has already passed on (a window of 2,048), so a player can send each one twice on bad connections |
| 5 `PROBE` | both ways | Echoed back as it is, to measure the path |
| 6 `PING` | to the relay | Ping this address: the same body as `OPEN`, with the count in place of the flags |
| 7 `PING_RESULT` | from the relay | The count, then each round trip in tenths of a millisecond (65535 if lost) |
| 8 `CLOSE` | to the relay | Close the session. Quiet sessions close by themselves after a minute |

## Tests

- [`test_relay.py`](test_relay.py) starts the relay on this machine and speaks the protocol to it: a probe, the refusals (a wrong key, a low port, private addresses), a real STUN request carried to Google and back, a packet sent twice arriving once, a stranger kept out of a session, and a ping through it. CI runs it with the newest Python and with Python 3.7.
- [`../install/test-relay-install.sh`](../install/test-relay-install.sh) tests the one-line installer on a throwaway machine: the service and its locks, the code, real traffic through the server's firewall, an update that keeps the key, a new port, a new key, a tampered download refused, and uninstalling.
