#!/bin/bash
# Riftline relay: one line on a Linux server, and it prints the relay code.
#
#   curl -fsSL https://zaimzamzuri.github.io/riftline/relay | sudo bash
#
# Run it again to update (the key stays). Options go after "bash -s --":
#   --port N      listen on UDP port N (default 29870)
#   --new-key     make a new key (relay codes given out before stop working)
#   --uninstall   remove the relay, its key and its firewall rule
#
# What it does: installs Python 3 if it's missing, downloads relay.py from
# the latest release and checks it against the release's SHA256SUMS, makes a
# key (root-only), runs the relay as a systemd service under its own
# unprivileged user, opens the port in ufw, firewalld or the image's iptables
# rules (as on Oracle Cloud), and prints the code to paste into Riftline.
set -euo pipefail

REPO=zaimzamzuri/riftline
PORT=29870
NEW_KEY=0
UNINSTALL=0
APP=/opt/riftline
ETC=/etc/riftline
UNIT=/etc/systemd/system/riftline-relay.service
USER_NAME=riftline-relay
# For testing a build before it's released: a folder holding relay.py and SHA256SUMS.
FROM=${RIFTLINE_FROM:-}

if [ -t 1 ]; then C=$'\033[1;36m' G=$'\033[32m' Y=$'\033[33m' B=$'\033[1m' N=$'\033[0m'; else C='' G='' Y='' B='' N=''; fi
say()  { printf '%s==>%s %s\n' "$C" "$N" "$*"; }
ok()   { printf '    %s✓%s %s\n' "$G" "$N" "$*"; }
warn() { printf '    %s!%s %s\n' "$Y" "$N" "$*"; }
die()  { printf '\033[31mriftline-relay: %s\033[0m\n' "$*" >&2; exit 1; }

while [ $# -gt 0 ]; do
  case $1 in
    --port) PORT=${2:-}; shift ;;
    --port=*) PORT=${1#*=} ;;
    --new-key) NEW_KEY=1 ;;
    --uninstall) UNINSTALL=1 ;;
    -h|--help) sed -n '2,17p' "$0" 2>/dev/null || true; exit 0 ;;
    *) die "unknown option $1 (try --port N, --new-key or --uninstall)" ;;
  esac
  shift
done

[ "$(id -u)" = 0 ] || die "run it as root: curl -fsSL https://zaimzamzuri.github.io/riftline/relay | sudo bash"
[ "$(uname -s)" = Linux ] || die "this installer is for Linux servers"
command -v systemctl >/dev/null && [ -d /run/systemd/system ] || die "this installer needs systemd (run relay.py by hand otherwise; see the README)"
case $PORT in ''|*[!0-9]*) die "--port takes a number" ;; esac
[ "$PORT" -ge 1024 ] && [ "$PORT" -le 65535 ] || die "choose a port from 1024 to 65535"

# ---------------------------------------------------------------- firewall

fw_open() {
  local p=$1
  if command -v ufw >/dev/null && ufw status 2>/dev/null | grep -q '^Status: active'; then
    ufw allow "$p/udp" comment 'Riftline relay' >/dev/null && ok "Opened UDP $p in ufw"
  elif command -v firewall-cmd >/dev/null && firewall-cmd --state >/dev/null 2>&1; then
    firewall-cmd -q --permanent --add-port="$p/udp" && firewall-cmd -q --reload && ok "Opened UDP $p in firewalld"
  elif command -v iptables >/dev/null && iptables -S INPUT 2>/dev/null | grep -Eq -- '-j (REJECT|DROP)|^-P INPUT DROP'; then
    # Images such as Oracle Cloud's end INPUT with a catch-all reject: go before it.
    if ! iptables -C INPUT -p udp --dport "$p" -m comment --comment riftline-relay -j ACCEPT 2>/dev/null; then
      local at
      at=$(iptables -L INPUT --line-numbers -n | awk '$2 == "REJECT" || $2 == "DROP" {print $1; exit}')
      iptables -I INPUT "${at:-1}" -p udp --dport "$p" -m comment --comment riftline-relay -j ACCEPT
    fi
    if command -v netfilter-persistent >/dev/null; then netfilter-persistent save >/dev/null 2>&1 || true
    elif [ -d /etc/iptables ]; then iptables-save > /etc/iptables/rules.v4; fi
    ok "Opened UDP $p in iptables (kept after a restart)"
  else
    ok "No ufw, firewalld or iptables rule here blocks UDP $p"
  fi
}

fw_close() {
  local p=$1
  if command -v ufw >/dev/null && ufw status 2>/dev/null | grep -q '^Status: active'; then
    ufw delete allow "$p/udp" >/dev/null 2>&1 || true
  fi
  if command -v firewall-cmd >/dev/null && firewall-cmd --state >/dev/null 2>&1; then
    firewall-cmd -q --permanent --remove-port="$p/udp" 2>/dev/null && firewall-cmd -q --reload || true
  fi
  if command -v iptables >/dev/null; then
    local changed=0
    while iptables -D INPUT -p udp --dport "$p" -m comment --comment riftline-relay -j ACCEPT 2>/dev/null; do changed=1; done
    if [ $changed = 1 ]; then
      if command -v netfilter-persistent >/dev/null; then netfilter-persistent save >/dev/null 2>&1 || true
      elif [ -d /etc/iptables ]; then iptables-save > /etc/iptables/rules.v4; fi
    fi
  fi
}

# ---------------------------------------------------------------- uninstall

if [ $UNINSTALL = 1 ]; then
  say "Removing the Riftline relay"
  old=$PORT
  [ -f $ETC/relay.conf ] && old=$(sed -n 's/^PORT=//p' $ETC/relay.conf)
  systemctl disable --now riftline-relay >/dev/null 2>&1 || true
  rm -f $UNIT /usr/local/bin/riftline-relay
  systemctl daemon-reload
  fw_close "${old:-$PORT}"
  rm -rf $APP $ETC
  id $USER_NAME >/dev/null 2>&1 && userdel $USER_NAME 2>/dev/null || true
  ok "Removed. Relay codes for this server no longer work."
  exit 0
fi

# Project OWN runs its own relay app, which also keeps its firewall in step.
if [ -x /usr/local/bin/own ] && systemctl is-active -q own-panel 2>/dev/null && [ "${RIFTLINE_ON_OWN:-}" != 1 ]; then
  die "this server runs Project OWN: install \"Riftline relay\" from its Apps page instead, which opens its firewall and shows the code there"
fi

# ---------------------------------------------------------------- python

say "Installing the Riftline relay"
python_ok() { command -v python3 >/dev/null && python3 -c 'import sys; sys.exit(sys.version_info < (3, 7))' 2>/dev/null; }
if ! python_ok; then
  if command -v apt-get >/dev/null; then DEBIAN_FRONTEND=noninteractive apt-get install -y -q python3 >/dev/null 2>&1 || { apt-get update -q >/dev/null 2>&1; DEBIAN_FRONTEND=noninteractive apt-get install -y -q python3 >/dev/null; }
  elif command -v dnf >/dev/null; then dnf install -y -q python3 >/dev/null
  elif command -v yum >/dev/null; then yum install -y -q python3 >/dev/null
  elif command -v zypper >/dev/null; then zypper -q -n install python3 >/dev/null
  elif command -v pacman >/dev/null; then pacman -S --noconfirm --needed python >/dev/null
  fi
  python_ok || die "it needs Python 3.7 or newer, and couldn't install it"
fi
ok "Python $(python3 -c 'import platform; print(platform.python_version())')"

# ---------------------------------------------------------------- relay.py

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
if [ -n "$FROM" ]; then
  cp "$FROM/relay.py" "$FROM/SHA256SUMS" "$tmp/"
else
  for f in relay.py SHA256SUMS; do
    curl -fsSL --retry 3 -o "$tmp/$f" "https://github.com/$REPO/releases/latest/download/$f" || die "couldn't download $f from GitHub"
  done
fi
want=$(awk '$2 == "relay.py" || $2 == "*relay.py" {print $1}' "$tmp/SHA256SUMS")
got=$(sha256sum "$tmp/relay.py" | cut -d' ' -f1)
[ -n "$want" ] && [ "$want" = "$got" ] || die "relay.py doesn't match the release's SHA256SUMS; nothing was changed"
version=$(sed -n 's/^VERSION = "\(.*\)"/\1/p' "$tmp/relay.py")
install -d -m 755 $APP
install -m 644 "$tmp/relay.py" $APP/relay.py
ok "Relay $version (checked against SHA256SUMS)"

# ---------------------------------------------------------------- user and key

id $USER_NAME >/dev/null 2>&1 || useradd --system --no-create-home --home-dir /nonexistent --shell /usr/sbin/nologin $USER_NAME 2>/dev/null \
  || useradd -r -M -d /nonexistent -s /sbin/nologin $USER_NAME
install -d -m 750 -o root -g $USER_NAME $ETC
if [ $NEW_KEY = 1 ] || [ ! -s $ETC/relay.key ]; then
  (umask 077; python3 $APP/relay.py --new-key > $ETC/relay.key)
  [ $NEW_KEY = 1 ] && ok "Made a new key: codes given out before stop working" || ok "Made a key"
else
  ok "Kept the key"
fi
chown root:$USER_NAME $ETC/relay.key
chmod 640 $ETC/relay.key
old=""
[ -f $ETC/relay.conf ] && old=$(sed -n 's/^PORT=//p' $ETC/relay.conf)
printf 'PORT=%s\n' "$PORT" > $ETC/relay.conf

# ---------------------------------------------------------------- service

cat > $UNIT <<EOF
[Unit]
Description=Riftline relay (lower ping for games)
Documentation=https://github.com/$REPO
After=network-online.target
Wants=network-online.target

[Service]
User=$USER_NAME
Group=$USER_NAME
ExecStart=$(command -v python3) -u $APP/relay.py --port $PORT --key-file $ETC/relay.key
Environment=PYTHONDONTWRITEBYTECODE=1
Restart=always
RestartSec=2
NoNewPrivileges=yes
CapabilityBoundingSet=
ProtectSystem=strict
ProtectHome=yes
PrivateTmp=yes
PrivateDevices=yes
ProtectKernelTunables=yes
ProtectKernelModules=yes
ProtectControlGroups=yes
RestrictNamespaces=yes
RestrictAddressFamilies=AF_INET AF_INET6
LockPersonality=yes
SystemCallArchitectures=native
MemoryMax=128M

[Install]
WantedBy=multi-user.target
EOF
systemctl daemon-reload
systemctl enable -q riftline-relay
systemctl restart riftline-relay
for _ in $(seq 1 20); do
  journalctl -u riftline-relay --since "-30s" -o cat 2>/dev/null | grep -q "listening on UDP 0.0.0.0:$PORT" && break
  sleep 0.5
done
systemctl is-active -q riftline-relay || { journalctl -u riftline-relay -n 15 --no-pager; die "the relay didn't start"; }
ok "Running as a service, as the unprivileged user $USER_NAME"

[ -n "$old" ] && [ "$old" != "$PORT" ] && fw_close "$old"
fw_open "$PORT"

# ---------------------------------------------------------------- the code

# "riftline-relay code" prints the code again later; "riftline-relay uninstall" removes it all.
cat > /usr/local/bin/riftline-relay <<'EOF'
#!/bin/bash
# Riftline relay: riftline-relay code | status | logs | update | new-key | uninstall
set -u
case ${1:-code} in
  code)
    [ "$(id -u)" = 0 ] || { echo "run it with sudo: sudo riftline-relay code" >&2; exit 1; }
    port=$(sed -n 's/^PORT=//p' /etc/riftline/relay.conf)
    ip=$(python3 /opt/riftline/relay.py --public-ip 2>/dev/null || true)
    [ -n "$ip" ] || ip=$(ip -4 -o addr show scope global 2>/dev/null | awk '{sub(/\/.*/, "", $4); print $4; exit}')
    echo "rift1:${ip:-YOUR-SERVER-IP}:$port:$(cat /etc/riftline/relay.key)" ;;
  status) systemctl status riftline-relay --no-pager ;;
  logs) journalctl -u riftline-relay -n 50 --no-pager ;;
  update) curl -fsSL https://zaimzamzuri.github.io/riftline/relay | bash ;;
  new-key) curl -fsSL https://zaimzamzuri.github.io/riftline/relay | bash -s -- --new-key ;;
  uninstall) curl -fsSL https://zaimzamzuri.github.io/riftline/relay | bash -s -- --uninstall ;;
  *) echo "usage: riftline-relay code | status | logs | update | new-key | uninstall" >&2; exit 2 ;;
esac
EOF
chmod 755 /usr/local/bin/riftline-relay

CODE=$(/usr/local/bin/riftline-relay code)
echo
printf '%s  Your relay code:%s\n\n    %s%s%s\n\n' "$B" "$N" "$C" "$CODE" "$N"
echo "  In Riftline on your PC, choose Add relay and paste it. Anyone with the"
echo "  code can use this relay, so give it only to friends."
echo
echo "  At a cloud provider, also allow UDP $PORT in its own firewall:"
echo "  Oracle Cloud: the subnet's security list; AWS: the security group;"
echo "  Google Cloud: a VPC firewall rule; Azure: the network security group."
echo
echo "  Show the code again: sudo riftline-relay code    Remove: sudo riftline-relay uninstall"
