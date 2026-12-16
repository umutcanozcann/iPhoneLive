"""Wi-Fi throughput between this PC and the board, without USB (firmware lib/SpeedTest).

    python tools/speed_test.py p4hid.local            # 8 MB each way + UDP
    python tools/speed_test.py 192.168.4.1 --mb 4

The password is OTA_PASSWORD from include/secrets.h (or --password).
"""
import argparse, os, re, socket, struct, threading, time

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
PORT = 5558


def password():
    with open(os.path.join(ROOT, "include", "secrets.h"), encoding="utf-8") as f:
        m = re.search(r'#define\s+OTA_PASSWORD\s+"([^"]*)"', f.read())
    if not m:
        raise SystemExit("OTA_PASSWORD not found in include/secrets.h: pass --password")
    return m.group(1)


def session(host, pw, cmd):
    s = socket.create_connection((host, PORT), timeout=15)
    s.sendall(b"AUTH " + pw.encode() + b"\n")
    if s.recv(16).strip() != b"OK":
        raise SystemExit("board refused the password")
    s.sendall(cmd.encode() + b"\n")
    return s


def line(s):
    out = b""
    while not out.endswith(b"\n"):
        c = s.recv(1)
        if not c:
            break
        out += c
    return out.decode().strip()


def mbit(nbytes, sec):
    return nbytes * 8 / sec / 1e6 if sec > 0 else 0


def pc_to_board(host, pw, n):
    s = session(host, pw, "RX %d" % n)
    chunk = b"\x5a" * 65536
    t0 = time.perf_counter()
    left = n
    while left > 0:
        s.sendall(chunk[:min(left, len(chunk))])
        left -= min(left, len(chunk))
    r = line(s).split()
    t = time.perf_counter() - t0
    s.close()
    got, ms = int(r[1]), int(r[2])
    print("PC -> board TCP : %6.2f Mbit/s  (%d bytes, board measured %d ms)" % (mbit(got, t), got, ms))


def board_to_pc(host, pw, n):
    s = session(host, pw, "TX %d" % n)
    t0 = time.perf_counter()
    got = 0
    while got < n:
        b = s.recv(65536)
        if not b:
            break
        got += len(b)
    t = time.perf_counter() - t0
    s.close()
    print("board -> PC TCP : %6.2f Mbit/s  (%d bytes)" % (mbit(got, t), got))


def board_to_pc_udp(host, pw, n):
    u = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    u.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 8 << 20)
    u.bind(("0.0.0.0", 0))
    u.settimeout(2.0)
    port = u.getsockname()[1]
    seen, first, last = set(), [None], [None]

    def rx():
        while True:
            try:
                d = u.recv(2048)
            except socket.timeout:
                return
            now = time.perf_counter()
            if first[0] is None:
                first[0] = now
            last[0] = now
            seen.add(struct.unpack_from("<I", d)[0])

    th = threading.Thread(target=rx)
    th.start()
    s = session(host, pw, "UDP %d %d" % (n, port))
    r = line(s).split()
    s.close()
    th.join()
    sent, failed, ms = int(r[1]), int(r[2]), int(r[3])
    got = len(seen)
    span = (last[0] - first[0]) if got > 1 else 0
    print("board -> PC UDP : %6.2f Mbit/s received (board sent %d datagrams in %d ms = %.2f Mbit/s; "
          "%d received, %.1f%% lost; %d send retries)"
          % (mbit(got * 1472, span), sent, ms, mbit(sent * 1472, ms / 1000), got,
             100.0 * (sent - got) / sent if sent else 0, failed))


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("host")
    ap.add_argument("--mb", type=float, default=8)
    ap.add_argument("--password")
    ap.add_argument("--runs", type=int, default=2)
    a = ap.parse_args()
    pw = a.password or password()
    n = int(a.mb * 1024 * 1024)
    for i in range(a.runs):
        print("--- run %d (%.0f MB)" % (i + 1, a.mb))
        pc_to_board(a.host, pw, n)
        board_to_pc(a.host, pw, n)
        board_to_pc_udp(a.host, pw, n)


if __name__ == "__main__":
    main()
