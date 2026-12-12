#!/usr/bin/env python3
"""Loopback throughput test for the S2HID USB Ethernet bridge (lib/NetPipe).

Run on the PC the board is plugged into: the PC plays both ends of the real data path.
  wifi->usb  frames go into the UDP tunnel, the board sends them on USB, and the
             Windows NCM adapter's receive counter is read.
  usb->wifi  UDP broadcasts are sent out of the NCM adapter, the board forwards them
             over the tunnel, and they are counted here.

    python net_loop_test.py --host s2hid.local [--seconds 5] [--size 1400] [--rate 0]
--rate is the offered load in Mbit/s (0 = as fast as possible).
"""
import argparse
import json
import os
import re
import socket
import subprocess
import threading
import time
import urllib.request

MARK = b'S2NLOOP!'


def read_password():
    here = os.path.dirname(os.path.abspath(__file__))
    with open(os.path.join(here, '..', 'include', 'secrets.h'), encoding='utf-8') as fh:
        return re.search(r'#define\s+OTA_PASSWORD\s+"([^"]*)"', fh.read()).group(1)


def ps(cmd):
    out = subprocess.run(['powershell', '-NoProfile', '-Command', cmd], capture_output=True, text=True)
    return out.stdout.strip()


def ncm_adapter():
    j = ps("$a = Get-NetAdapter | Where-Object InterfaceDescription -match 'S2HID'; "
           "if ($a) { $ip = (Get-NetIPAddress -InterfaceIndex $a.ifIndex -AddressFamily IPv4 "
           "-ErrorAction SilentlyContinue | Select-Object -First 1).IPAddress; "
           "[pscustomobject]@{Name=$a.Name; Index=$a.ifIndex; Mac=$a.MacAddress; Ip=$ip} | ConvertTo-Json }")
    if not j:
        raise SystemExit('S2HID NCM adapter not found')
    return json.loads(j)


def adapter_rx_bytes(name):
    return int(ps(f"(Get-NetAdapterStatistics -Name '{name}').ReceivedBytes"))


def board_info(host):
    return json.loads(urllib.request.urlopen(f'http://{host}/info', timeout=5).read())


class Tunnel:
    def __init__(self, host, port, password):
        self.addr = (host, port)
        self.s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.s.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 4 << 20)
        self.s.setsockopt(socket.SOL_SOCKET, socket.SO_SNDBUF, 1 << 20)
        self.s.settimeout(2)
        self.s.sendto(b'H' + password.encode(), self.addr)
        data, _ = self.s.recvfrom(64)
        if data != b'A':
            raise SystemExit(f'tunnel hello rejected: {data!r}')
        self.hello = b'H' + password.encode()
        self.alive = True
        threading.Thread(target=self._keepalive, daemon=True).start()

    def _keepalive(self):
        # a repeated hello (not just 'K') also restores the peer if the board dropped it
        while self.alive:
            time.sleep(5)
            self.s.sendto(self.hello, self.addr)


def paced(seconds, rate_mbps, size, send):
    """Calls send() for `seconds`, at rate_mbps (0 = flat out). Returns frames sent."""
    n = 0
    t0 = time.perf_counter()
    interval = (size * 8) / (rate_mbps * 1e6) if rate_mbps > 0 else 0
    while (now := time.perf_counter()) - t0 < seconds:
        if interval and n * interval > now - t0:
            time.sleep(min(0.002, n * interval - (now - t0)))
            continue
        try:
            send()
            n += 1
        except OSError:  # local socket buffer full (WinError 10055): back off briefly
            time.sleep(0.001)
    return n


def test_wifi_to_usb(tun, host, adapter, seconds, size, rate):
    eth = bytes.fromhex('ffffffffffff') + bytes.fromhex('020000000001') + b'\x88\xb5'
    frame = b'F' + eth + MARK + bytes(max(0, size - len(eth) - len(MARK)))
    flen = len(frame) - 1
    rx0, i0 = adapter_rx_bytes(adapter['Name']), board_info(host)
    sent = paced(seconds, rate, flen, lambda: tun.s.sendto(frame, tun.addr))
    time.sleep(1.0)
    rx1, i1 = adapter_rx_bytes(adapter['Name']), board_info(host)
    got = rx1 - rx0
    tx = i1['net_usb_tx_frames'] - i0['net_usb_tx_frames']
    drop = i1['net_usb_tx_dropped'] - i0['net_usb_tx_dropped']
    print(f'wifi->usb: offered {sent} frames x {flen} B ({sent * flen * 8 / seconds / 1e6:.2f} Mbit/s offered)')
    print(f'           board sent on USB {tx}, dropped {drop}; adapter received {got} B '
          f'= {got * 8 / seconds / 1e6:.2f} Mbit/s ({tx / max(1, sent) * 100:.0f}% of frames)')


def test_usb_to_wifi(tun, host, adapter, seconds, size, rate):
    counts = {'frames': 0, 'bytes': 0}
    stop = threading.Event()

    def rx():
        tun.s.settimeout(0.5)
        while not stop.is_set():
            try:
                data, _ = tun.s.recvfrom(2048)
            except socket.timeout:
                continue
            if data[:1] == b'F' and MARK in data:
                counts['frames'] += 1
                counts['bytes'] += len(data) - 1

    th = threading.Thread(target=rx, daemon=True)
    th.start()
    out = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    out.setsockopt(socket.SOL_SOCKET, socket.SO_BROADCAST, 1)
    out.bind((adapter['Ip'], 0))
    payload = MARK + bytes(max(0, size - 42 - len(MARK)))  # 14 Ethernet + 20 IP + 8 UDP
    i0 = board_info(host)
    sent = paced(seconds, rate, len(payload) + 42, lambda: out.sendto(payload, ('169.254.255.255', 9)))
    time.sleep(1.0)
    stop.set()
    th.join()
    i1 = board_info(host)
    rx = i1['net_usb_rx_frames'] - i0['net_usb_rx_frames']
    drop = i1['net_usb_rx_dropped'] - i0['net_usb_rx_dropped']
    flen = len(payload) + 42
    print(f'usb->wifi: offered {sent} frames x {flen} B ({sent * flen * 8 / seconds / 1e6:.2f} Mbit/s offered)')
    print(f'           board got from USB {rx} (all frames), not forwarded {drop}; tunnel delivered '
          f'{counts["frames"]} = {counts["bytes"] * 8 / seconds / 1e6:.2f} Mbit/s '
          f'({counts["frames"] / max(1, sent) * 100:.0f}% of frames)')


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--host', default='s2hid.local')
    ap.add_argument('--port', type=int, default=5556)
    ap.add_argument('--seconds', type=float, default=5)
    ap.add_argument('--size', type=int, default=1400, help='Ethernet frame size in bytes')
    ap.add_argument('--rate', default='0', help='offered Mbit/s, comma list allowed (2,4,8); 0 = flat out')
    ap.add_argument('--only', choices=['wifi2usb', 'usb2wifi'])
    a = ap.parse_args()
    adapter = ncm_adapter()
    print(f"NCM adapter {adapter['Name']} (ifIndex {adapter['Index']}) {adapter['Mac']} {adapter['Ip']}")
    tun = Tunnel(a.host, a.port, read_password())
    print('tunnel hello accepted')
    for rate in [float(r) for r in a.rate.split(',')]:
        print(f'--- offered {rate:g} Mbit/s' if rate else '--- offered: flat out')
        if a.only != 'usb2wifi':
            test_wifi_to_usb(tun, a.host, adapter, a.seconds, a.size, rate)
        if a.only != 'wifi2usb':
            test_usb_to_wifi(tun, a.host, adapter, a.seconds, a.size, rate)
    tun.alive = False


if __name__ == '__main__':
    main()
