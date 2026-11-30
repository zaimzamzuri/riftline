#!/bin/bash
# Tests install/relay.sh on this machine, as root: install, the service and
# its locks, the code, real traffic through it, an update that keeps the key,
# a new port, a new key, and uninstalling. Only on a throwaway machine (a VM,
# a WSL distro or a CI runner): it installs a service and changes the firewall.
#   sudo bash install/test-relay-install.sh [FOLDER with relay.py and SHA256SUMS]
set -u
HERE=$(cd "$(dirname "$0")" && pwd)
DIST=${1:-}
if [ -z "$DIST" ]; then
  DIST=$(mktemp -d)
  cp "$HERE/../relay/relay.py" "$DIST/"
  (cd "$DIST" && sha256sum relay.py > SHA256SUMS)
fi
pass=0; fail=0
ok()   { echo "PASS $*"; pass=$((pass+1)); }
bad()  { echo "FAIL $*"; fail=$((fail+1)); }
check(){ if eval "$2"; then ok "$1"; else bad "$1"; fi; }
inst() { RIFTLINE_FROM=$DIST bash "$HERE/relay.sh" "$@"; }

# A Riftline client: opens a session to Google's STUN server through the relay.
cat > /tmp/riftline-client.py <<'EOF'
import os, socket, struct, sys
port, key, host = int(sys.argv[1]), sys.argv[2].encode(), sys.argv[3]
H = struct.Struct("!2sBBQI")
c = socket.socket(socket.AF_INET, socket.SOCK_DGRAM); c.settimeout(3)
at = (host, port)
stun = socket.gethostbyname("stun.l.google.com")
c.sendto(H.pack(b"GR", 1, 1, 7, 0) + bytes([0, len(key)]) + key + bytes([4]) + socket.inet_aton(stun) + struct.pack("!H", 19302), at)
d = c.recv(2048)
if d[3] != 2: sys.exit("not opened: %r" % d[16:])
tid = os.urandom(12)
c.sendto(H.pack(b"GR", 1, 4, 7, 1) + struct.pack("!HHI", 1, 0, 0x2112A442) + tid, at)
d = c.recv(2048)
sys.exit(0 if d[3] == 4 and d[16:18] == b"\x01\x01" and d[24:36] == tid else 1)
EOF
# Sent to the server's own network address, not loopback, so it passes its firewall.
IP=$(ip -4 -o addr show scope global | awk '{sub(/\/.*/, "", $4); print $4; exit}')
client() { python3 /tmp/riftline-client.py "$1" "$2" "$IP"; }
traffic() { local code; code=$(riftline-relay code); client "$(echo "$code" | cut -d: -f3)" "${code##*:}"; }

echo "-- installing"
OUT=$(inst 2>&1); echo "$OUT" | sed 's/^/     | /' | grep -v 'rift1:'
CODE=$(echo "$OUT" | grep -o 'rift1:[^ ]*' | sed 's/\x1b\[[0-9;]*m//g' | head -1)
KEY=${CODE##*:}
check "it prints a relay code (rift1:ADDRESS:29870:KEY)" "echo '$CODE' | grep -Eq '^rift1:[0-9.]+:29870:[A-Za-z0-9_-]{24}$'"
check "the service runs, and starts with the server" "systemctl is-active -q riftline-relay && systemctl is-enabled -q riftline-relay"
check "as its own unprivileged user" "[ \"\$(ps -o user= -p \$(systemctl show -p MainPID --value riftline-relay))\" = riftline-relay ]"
check "with no capabilities and no new privileges" "grep -Eq '^CapEff:\s+0+$' /proc/\$(systemctl show -p MainPID --value riftline-relay)/status && grep -q '^NoNewPrivs:\s*1' /proc/\$(systemctl show -p MainPID --value riftline-relay)/status"
check "the key is readable by root and the relay only" "[ \"\$(stat -c '%a %U %G' /etc/riftline/relay.key)\" = '640 root riftline-relay' ]"
check "it listens on UDP 29870" "ss -uln | grep -q ':29870 '"
check "the code holds the key it uses" "[ \"\$(cat /etc/riftline/relay.key)\" = '$KEY' ]"
check "riftline-relay code shows the same code again" "[ \"\$(riftline-relay code)\" = '$CODE' ]"
check "it carries a game's packets (STUN to Google and back)" "traffic"
check "a wrong key is refused" "! client 29870 not-the-key 2>/dev/null"
if iptables -S INPUT 2>/dev/null | grep -q -- '-j REJECT'; then
  check "iptables lets it in, before the catch-all reject" "iptables -S INPUT | grep -n -- '-j REJECT\|riftline-relay' | head -1 | grep -q riftline-relay"
fi
if command -v ufw >/dev/null && ufw status | grep -q 'Status: active'; then
  check "ufw allows the port" "ufw status | grep -q '29870/udp'"
fi

echo "-- running it again (an update)"
inst >/dev/null 2>&1
check "the key stays" "[ \"\$(cat /etc/riftline/relay.key)\" = '$KEY' ] && systemctl is-active -q riftline-relay"
cp "$DIST/relay.py" /tmp/riftline-bad.py; echo "# changed" >> "$DIST/relay.py"
check "a relay.py that doesn't match SHA256SUMS is refused" "! inst >/dev/null 2>&1 && systemctl is-active -q riftline-relay && ! grep -q '# changed' /opt/riftline/relay.py"
cp /tmp/riftline-bad.py "$DIST/relay.py"

echo "-- another port, then a new key"
inst --port 29999 >/dev/null 2>&1
check "it moves to UDP 29999" "ss -uln | grep -q ':29999 ' && ! ss -uln | grep -q ':29870 ' && riftline-relay code | grep -q ':29999:'"
check "and carries traffic there" "traffic"
inst --port 29999 --new-key >/dev/null 2>&1
check "--new-key makes a new key" "[ \"\$(cat /etc/riftline/relay.key)\" != '$KEY' ] && traffic"
check "and the old one stops working" "! client 29999 '$KEY' 2>/dev/null"
if command -v ufw >/dev/null && ufw status | grep -q 'Status: active'; then
  check "ufw allows the new port, not the old one" "ufw status | grep -q '29999/udp' && ! ufw status | grep -q '29870/udp'"
fi

echo "-- uninstalling"
inst --uninstall >/dev/null 2>&1
check "the service, files and user are gone" "! systemctl cat riftline-relay >/dev/null 2>&1 && [ ! -e /opt/riftline ] && [ ! -e /etc/riftline ] && [ ! -e /usr/local/bin/riftline-relay ] && ! id riftline-relay >/dev/null 2>&1"
check "nothing listens any more" "! ss -uln | grep -q ':29999 '"
check "no firewall rule is left" "! (iptables -S INPUT 2>/dev/null | grep -q riftline-relay) && ! (command -v ufw >/dev/null && ufw status | grep -q 29999)"
echo "== $pass passed, $fail failed"
[ $fail = 0 ]
