"""Tests relay.py by speaking Riftline's protocol to it, on this machine.

It starts the relay on 127.0.0.1, then checks: probes echo; a wrong key, a
low port and a private address are refused; a session carries a STUN request
to Google and the answer back, passing a packet sent twice only once; a
stranger can't use someone else's session; a ping through the relay answers.
Needs internet (for Google's STUN server and the ping). Run: python3 test_relay.py
"""
import os
import socket
import struct
import subprocess
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
PORT = 29871
KEY = b"test_key_0123456789"
H = struct.Struct("!2sBBQI")
OPEN, OPENED, REFUSED, DATA, PROBE, PING, PING_RESULT, CLOSE = range(1, 9)
failed = 0


def check(name, ok, extra=""):
    global failed
    print(("PASS " if ok else "FAIL ") + name + (("   [%s]" % extra) if extra else ""), flush=True)
    if not ok:
        failed += 1


def kind(d):
    return H.unpack_from(d)[2] if d and len(d) >= H.size else None


def target(k, sid, flags, key, ip, port):
    return H.pack(b"GR", 1, k, sid, 0) + bytes([flags, len(key)]) + key + bytes([4]) + socket.inet_aton(ip) + struct.pack("!H", port)


relay = subprocess.Popen([sys.executable, os.path.join(HERE, "relay.py"), "--listen", "127.0.0.1", "--port", str(PORT), "--key", KEY.decode()],
                         stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
time.sleep(1.0)
at = ("127.0.0.1", PORT)
c = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
c.settimeout(3.0)


def recv(s=c):
    try:
        return s.recvfrom(65535)[0]
    except socket.timeout:
        return None


try:
    c.sendto(H.pack(b"GR", 1, PROBE, 77, 3) + b"12345678", at)
    d = recv()
    check("a probe is echoed", kind(d) == PROBE and H.unpack_from(d)[4] == 3 and d[16:] == b"12345678")

    stun = socket.gethostbyname("stun.l.google.com")
    c.sendto(target(OPEN, 1, 0, b"not-the-key", stun, 19302), at)
    d = recv()
    check("a wrong key is refused", kind(d) == REFUSED and b"wrong key" in d)
    c.sendto(target(OPEN, 2, 0, KEY, stun, 53), at)
    d = recv()
    check("ports below 1024 are refused", kind(d) == REFUSED and b"below 1024" in d)
    for ip in ("192.168.1.1", "10.0.0.1", "127.0.0.1", "100.64.0.1"):
        c.sendto(target(OPEN, 3, 0, KEY, ip, 7000), at)
        d = recv()
        check("a private address (%s) is refused" % ip, kind(d) == REFUSED and b"public" in d)

    c.sendto(target(OPEN, 42, 1, KEY, stun, 19302), at)
    d = recv()
    check("a session to a public server opens", kind(d) == OPENED)
    tid = os.urandom(12)
    request = struct.pack("!HHI", 1, 0, 0x2112A442) + tid
    # The same packet twice (sequence 1): the server must get it once. The
    # session asked for every reply twice (flag 1).
    c.sendto(H.pack(b"GR", 1, DATA, 42, 1) + request, at)
    c.sendto(H.pack(b"GR", 1, DATA, 42, 1) + request, at)
    got = []
    t0 = time.time()
    while time.time() - t0 < 2.5:
        d = recv()
        if d is None:
            break
        got.append(d)
    data = [x for x in got if kind(x) == DATA]
    seqs = [H.unpack_from(x)[4] for x in data]
    check("a STUN request goes to Google and the answer comes back", bool(data) and data[0][16:18] == b"\x01\x01" and data[0][24:36] == tid)
    check("a packet sent twice reaches the server once, and each reply comes twice", seqs == [1, 1], "reply sequences %s" % seqs)

    s2 = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    s2.settimeout(1.5)
    s2.sendto(H.pack(b"GR", 1, DATA, 42, 2) + struct.pack("!HHI", 1, 0, 0x2112A442) + os.urandom(12), at)
    check("a stranger can't use someone else's session", recv(s2) is None and recv() is None)

    # A ping through the relay. Some networks (cloud CI machines among them)
    # drop pings now and then, so try two targets, a few times each.
    c.settimeout(10.0)
    answered, seen = False, []
    for attempt, ip in enumerate(["1.1.1.1", "8.8.8.8"] * 2):
        time.sleep(0.6 if attempt else 0)  # the relay allows two pings a second per player
        c.sendto(target(PING, 99 + attempt, 4, KEY, ip, 0), at)
        d = recv()
        if kind(d) == PING_RESULT:
            n = d[16]
            rtts = [struct.unpack("!H", d[17 + 2 * i:19 + 2 * i])[0] for i in range(n)]
            seen.append("%s %s" % (ip, [None if r == 0xFFFF else r / 10 for r in rtts]))
            if n == 4 and any(r != 0xFFFF for r in rtts):
                answered = True
                break
    if answered:
        check("a ping through the relay answers", True, "ms: " + seen[-1])
    else:
        # Is it the relay, or can't this machine ping out at all?
        flag = "-n" if sys.platform == "win32" else "-c"
        try:
            here = subprocess.run(["ping", flag, "2", "8.8.8.8"], capture_output=True, timeout=15).returncode == 0
        except (OSError, subprocess.SubprocessError):
            here = False
        if here:
            check("a ping through the relay answers", False, "; ".join(seen) or "no answer")
        else:
            print("SKIP a ping through the relay: this machine can't ping out either (%s)" % ("; ".join(seen) or "no answer"), flush=True)
    c.sendto(H.pack(b"GR", 1, CLOSE, 42, 0), at)
    time.sleep(0.3)
finally:
    relay.terminate()
    out = relay.communicate(timeout=5)[0]
    check("the relay logged the session opening and closing", "open  " in out and "close " in out)
    print("---- relay log\n" + out.strip())
print("%s (%d failed)" % ("ALL PASS" if not failed else "SOME FAILED", failed))
sys.exit(1 if failed else 0)
