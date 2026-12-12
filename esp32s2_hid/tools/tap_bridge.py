#!/usr/bin/env python3
"""PC end of the S2HID USB Ethernet bridge (lib/NetPipe): joins the board's UDP tunnel
to a Windows TAP-Windows6 adapter, so the USB host on the board (e.g. an iPhone) and
this PC share one Ethernet segment (link-local 169.254.x.x, mDNS, AirPlay, ...).

    python tap_bridge.py --host s2hid.local [--adapter "S2HID TAP"] [--pcap bridge.pcap]

Needs tap-windows6 (see D:\\CODE\\Tools\\tap-windows6-9.27.0). Ctrl+C stops the bridge
and sets the adapter's media status back to disconnected.
"""
import argparse
import ctypes
import ctypes.wintypes as wt
import json
import os
import re
import socket
import struct
import subprocess
import sys
import threading
import time

k32 = ctypes.WinDLL('kernel32', use_last_error=True)
GENERIC_READ, GENERIC_WRITE = 0x80000000, 0x40000000
OPEN_EXISTING = 3
FILE_ATTRIBUTE_SYSTEM, FILE_FLAG_OVERLAPPED = 0x4, 0x40000000
ERROR_IO_PENDING = 997
INVALID_HANDLE = wt.HANDLE(-1).value


def tap_ctl(fn):  # CTL_CODE(FILE_DEVICE_UNKNOWN, fn, METHOD_BUFFERED, FILE_ANY_ACCESS)
    return (0x22 << 16) | (fn << 2)


TAP_IOCTL_GET_MAC, TAP_IOCTL_GET_VERSION, TAP_IOCTL_SET_MEDIA_STATUS = tap_ctl(1), tap_ctl(2), tap_ctl(6)

# The board cannot reassemble IP fragments: tunnel datagrams to it must fit in one
# 1500-byte IP packet (1472 bytes of UDP payload = 'F' + frame).
MAX_FRAME_TO_BOARD = 1471


class OVERLAPPED(ctypes.Structure):
    _fields_ = [('Internal', ctypes.c_void_p), ('InternalHigh', ctypes.c_void_p),
                ('Offset', wt.DWORD), ('OffsetHigh', wt.DWORD), ('hEvent', wt.HANDLE)]


k32.CreateFileW.restype = wt.HANDLE
k32.CreateFileW.argtypes = [wt.LPCWSTR, wt.DWORD, wt.DWORD, ctypes.c_void_p, wt.DWORD, wt.DWORD, wt.HANDLE]
k32.CreateEventW.restype = wt.HANDLE
k32.CreateEventW.argtypes = [ctypes.c_void_p, wt.BOOL, wt.BOOL, wt.LPCWSTR]
for fn in (k32.ReadFile, k32.WriteFile):
    fn.argtypes = [wt.HANDLE, ctypes.c_void_p, wt.DWORD, ctypes.POINTER(wt.DWORD), ctypes.POINTER(OVERLAPPED)]
k32.GetOverlappedResult.argtypes = [wt.HANDLE, ctypes.POINTER(OVERLAPPED), ctypes.POINTER(wt.DWORD), wt.BOOL]
k32.DeviceIoControl.argtypes = [wt.HANDLE, wt.DWORD, ctypes.c_void_p, wt.DWORD, ctypes.c_void_p, wt.DWORD,
                                ctypes.POINTER(wt.DWORD), ctypes.POINTER(OVERLAPPED)]
k32.CloseHandle.argtypes = [wt.HANDLE]


class Tap:
    """Overlapped I/O on the TAP device (a synchronous handle would serialise the
    blocking read with writes from the other thread)."""

    def __init__(self, guid):
        path = r'\\.\Global\%s.tap' % guid
        self.h = k32.CreateFileW(path, GENERIC_READ | GENERIC_WRITE, 0, None, OPEN_EXISTING,
                                 FILE_ATTRIBUTE_SYSTEM | FILE_FLAG_OVERLAPPED, None)
        if self.h in (None, INVALID_HANDLE):
            raise OSError(ctypes.get_last_error(), f'cannot open {path} (run as administrator?)')
        self._rd = self._ov()
        self._wr = self._ov()
        self._wlock = threading.Lock()

    @staticmethod
    def _ov():
        ov = OVERLAPPED()
        ov.hEvent = k32.CreateEventW(None, True, False, None)
        return ov

    def _finish(self, ok, ov):
        n = wt.DWORD(0)
        if not ok and ctypes.get_last_error() != ERROR_IO_PENDING:
            raise OSError(ctypes.get_last_error(), 'TAP I/O failed')
        if not k32.GetOverlappedResult(self.h, ctypes.byref(ov), ctypes.byref(n), True):
            raise OSError(ctypes.get_last_error(), 'TAP I/O failed')
        return n.value

    def ioctl(self, code, inp=b'', out_len=0):
        ov = self._ov()
        ib = ctypes.create_string_buffer(inp, len(inp)) if inp else None
        ob = ctypes.create_string_buffer(out_len) if out_len else None
        n = wt.DWORD(0)
        ok = k32.DeviceIoControl(self.h, code, ib, len(inp), ob, out_len, ctypes.byref(n), ctypes.byref(ov))
        got = self._finish(ok, ov)
        k32.CloseHandle(ov.hEvent)
        return ob.raw[:got] if ob else b''

    def set_media(self, connected):
        self.ioctl(TAP_IOCTL_SET_MEDIA_STATUS, struct.pack('<I', 1 if connected else 0), 4)

    def read(self, buf):
        ok = k32.ReadFile(self.h, buf, len(buf), None, ctypes.byref(self._rd))
        return self._finish(ok, self._rd)

    def write(self, data):
        with self._wlock:
            b = ctypes.create_string_buffer(data, len(data))
            ok = k32.WriteFile(self.h, b, len(data), None, ctypes.byref(self._wr))
            return self._finish(ok, self._wr)


def read_password():
    here = os.path.dirname(os.path.abspath(__file__))
    with open(os.path.join(here, '..', 'include', 'secrets.h'), encoding='utf-8') as fh:
        return re.search(r'#define\s+OTA_PASSWORD\s+"([^"]*)"', fh.read()).group(1)


def adapter_guid(name):
    out = subprocess.run(['powershell', '-NoProfile', '-Command',
                          f"Get-NetAdapter -Name '{name}' | Select-Object InterfaceGuid, InterfaceDescription, "
                          f"MacAddress | ConvertTo-Json"], capture_output=True, text=True).stdout
    if not out.strip():
        raise SystemExit(f"adapter '{name}' not found")
    j = json.loads(out)
    if 'TAP-Windows' not in j['InterfaceDescription']:
        raise SystemExit(f"adapter '{name}' is not a TAP-Windows adapter")
    return j['InterfaceGuid'], j['MacAddress']


class Pcap:
    def __init__(self, path):
        self.f = open(path, 'wb')
        self.f.write(struct.pack('<IHHiIII', 0xA1B2C3D4, 2, 4, 0, 0, 65535, 1))
        self.lock = threading.Lock()

    def write(self, frame):
        t = time.time()
        with self.lock:
            self.f.write(struct.pack('<IIII', int(t), int((t % 1) * 1e6), len(frame), len(frame)) + frame)
            self.f.flush()


def main():
    ap = argparse.ArgumentParser(description='S2HID USB Ethernet <-> TAP bridge')
    ap.add_argument('--host', default='s2hid.local', help='board address (tunnel)')
    ap.add_argument('--port', type=int, default=5556)
    ap.add_argument('--adapter', default='S2HID TAP')
    ap.add_argument('--pcap', default=None, help='record both directions to this pcap file')
    a = ap.parse_args()

    guid, mac = adapter_guid(a.adapter)
    tap = Tap(guid)
    tap.set_media(True)
    print(f"TAP '{a.adapter}' {mac} {guid}: media connected")
    pcap = Pcap(a.pcap) if a.pcap else None

    board = (a.host, a.port)
    hello = b'H' + read_password().encode()
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    s.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 4 << 20)
    s.settimeout(2)
    s.sendto(hello, board)
    try:
        if s.recvfrom(64)[0] != b'A':
            raise SystemExit('tunnel hello rejected')
    except socket.timeout:
        raise SystemExit(f'no answer from the board at {a.host}:{a.port}')
    s.settimeout(None)
    print(f'tunnel to {a.host}:{a.port} open')

    st = {'to_usb': 0, 'to_usb_b': 0, 'from_usb': 0, 'from_usb_b': 0, 'too_big': 0}
    stop = threading.Event()

    def tap_to_board():
        buf = ctypes.create_string_buffer(2048)
        while not stop.is_set():
            n = tap.read(buf)
            frame = buf.raw[:n]
            if n > MAX_FRAME_TO_BOARD:
                st['too_big'] += 1
                continue
            s.sendto(b'F' + frame, board)
            st['to_usb'] += 1
            st['to_usb_b'] += n
            if pcap:
                pcap.write(frame)

    def board_to_tap():
        while not stop.is_set():
            data, src = s.recvfrom(4096)
            if src[0] != a.host or data[:1] != b'F':
                continue
            frame = data[1:]
            tap.write(frame)
            st['from_usb'] += 1
            st['from_usb_b'] += len(frame)
            if pcap:
                pcap.write(frame)

    def keepalive():
        while not stop.wait(5):
            s.sendto(hello, board)  # also restores the peer if the board dropped it

    for fn in (tap_to_board, board_to_tap, keepalive):
        threading.Thread(target=fn, daemon=True).start()

    last = dict(st)
    t_last = time.time()
    try:
        while True:
            time.sleep(5)
            now = time.time()
            dt = now - t_last
            rate_in = (st['from_usb_b'] - last['from_usb_b']) * 8 / dt / 1e6
            rate_out = (st['to_usb_b'] - last['to_usb_b']) * 8 / dt / 1e6
            print(f"{time.strftime('%H:%M:%S')}  usb->pc {st['from_usb']} fr {rate_in:5.2f} Mbit/s   "
                  f"pc->usb {st['to_usb']} fr {rate_out:5.2f} Mbit/s   too big {st['too_big']}", flush=True)
            last, t_last = dict(st), now
    except KeyboardInterrupt:
        pass
    finally:
        stop.set()
        tap.set_media(False)
        print('media disconnected, bridge stopped')


if __name__ == '__main__':
    sys.exit(main())
