#!/usr/bin/env python3
"""Shows the Ethernet frames the USB host (e.g. an iPhone) sends to the S2HID board,
received over the UDP tunnel (lib/NetPipe), and writes them to a pcap file.

    python net_dump.py --host s2hid.local [--seconds 60] [--pcap capture.pcap]
"""
import argparse
import os
import re
import socket
import struct
import time


def read_password():
    here = os.path.dirname(os.path.abspath(__file__))
    with open(os.path.join(here, '..', 'include', 'secrets.h'), encoding='utf-8') as fh:
        return re.search(r'#define\s+OTA_PASSWORD\s+"([^"]*)"', fh.read()).group(1)


def mac(b):
    return ':'.join(f'{x:02x}' for x in b)


ETHERTYPES = {0x0800: 'IPv4', 0x0806: 'ARP', 0x86DD: 'IPv6', 0x88B5: 'test'}
IP_PROTO = {1: 'ICMP', 2: 'IGMP', 6: 'TCP', 17: 'UDP', 58: 'ICMPv6'}
PORTS = {53: 'DNS', 67: 'DHCP', 68: 'DHCP', 137: 'NetBIOS', 138: 'NetBIOS', 5353: 'mDNS',
         5355: 'LLMNR', 1900: 'SSDP', 7000: 'AirPlay', 7100: 'AirPlay', 62078: 'lockdown'}


def summary(f):
    if len(f) < 14:
        return f'short frame {len(f)} B'
    et = struct.unpack('!H', f[12:14])[0]
    s = f'{mac(f[6:12])} > {mac(f[0:6])} {ETHERTYPES.get(et, hex(et))} {len(f)} B'
    if et == 0x0800 and len(f) >= 34:
        proto = f[23]
        src, dst = socket.inet_ntoa(f[26:30]), socket.inet_ntoa(f[30:34])
        s += f' {src} > {dst} {IP_PROTO.get(proto, proto)}'
        ihl = (f[14] & 0x0F) * 4
        if proto in (6, 17) and len(f) >= 14 + ihl + 4:
            sp, dp = struct.unpack('!HH', f[14 + ihl:18 + ihl])
            s += f' {sp} > {dp}'
            name = PORTS.get(dp) or PORTS.get(sp)
            if name:
                s += f' ({name})'
    elif et == 0x86DD and len(f) >= 54:
        nh = f[20]
        src = socket.inet_ntop(socket.AF_INET6, f[22:38])
        dst = socket.inet_ntop(socket.AF_INET6, f[38:54])
        s += f' {src} > {dst} {IP_PROTO.get(nh, nh)}'
        if nh in (6, 17) and len(f) >= 58:
            sp, dp = struct.unpack('!HH', f[54:58])
            s += f' {sp} > {dp}'
            name = PORTS.get(dp) or PORTS.get(sp)
            if name:
                s += f' ({name})'
    elif et == 0x0806 and len(f) >= 42:
        op = struct.unpack('!H', f[20:22])[0]
        s += f" {'who-has' if op == 1 else 'reply'} {socket.inet_ntoa(f[38:42])} tell {socket.inet_ntoa(f[28:32])}"
    return s


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--host', default='s2hid.local')
    ap.add_argument('--port', type=int, default=5556)
    ap.add_argument('--seconds', type=float, default=60)
    ap.add_argument('--pcap', default=None, help='write frames to this pcap file')
    a = ap.parse_args()

    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    s.settimeout(2)
    s.sendto(b'H' + read_password().encode(), (a.host, a.port))
    if s.recvfrom(64)[0] != b'A':
        raise SystemExit('tunnel hello rejected')
    print('tunnel open, waiting for frames from the USB host...')
    pcap = None
    if a.pcap:
        pcap = open(a.pcap, 'wb')
        pcap.write(struct.pack('<IHHiIII', 0xA1B2C3D4, 2, 4, 0, 0, 65535, 1))  # Ethernet
    t0 = last_ka = time.time()
    n = 0
    s.settimeout(1)
    while time.time() - t0 < a.seconds:
        if time.time() - last_ka > 5:
            s.sendto(b'H' + read_password().encode(), (a.host, a.port))  # also restores a dropped peer
            last_ka = time.time()
        try:
            data, _ = s.recvfrom(2048)
        except socket.timeout:
            continue
        if data[:1] != b'F':
            continue
        f = data[1:]
        n += 1
        now = time.time()
        print(f'{now - t0:7.2f}  {summary(f)}')
        if pcap:
            pcap.write(struct.pack('<IIII', int(now), int((now % 1) * 1e6), len(f), len(f)) + f)
            pcap.flush()
    print(f'{n} frames')
    if pcap:
        pcap.close()


if __name__ == '__main__':
    main()
