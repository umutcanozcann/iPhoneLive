#!/usr/bin/env python3
"""PC client for the S2HID USB HID pipe (ESP32-S2 firmware, lib/HidPipe).

The board is a dumb pipe: this client builds raw HID reports and delays, the board
replays them on USB with device-side timing. Gesture timings come from the BLE HID
server that was verified on an iPhone (settle 150 ms before a click, 40 ms per wheel
notch, wheel +1 scrolls content down, 50 ms key hold, 30/30 ms per typed character).

Command line:
    python s2hid.py [--host s2hid.local] info
    python s2hid.py key cmd+h            python s2hid.py type "hello" [--layout trq]
    python s2hid.py tap 0.5 0.5          python s2hid.py long 0.5 0.5 [800]
    python s2hid.py scroll 0.5 0.5 3     python s2hid.py move 10 -10
    python s2hid.py click [left|right]   python s2hid.py consumer 0x00E9
    python s2hid.py raw 1 0000040000000000   python s2hid.py release
"""
import argparse
import json
import os
import re
import socket
import sys

ABS_MAX = 32767
BTN_LEFT, BTN_RIGHT, BTN_MIDDLE = 0x01, 0x02, 0x04
CTRL, SHIFT, ALT, GUI = 0x01, 0x02, 0x04, 0x08
RID_KEYBOARD, RID_MOUSE, RID_CONSUMER, RID_ABS = 1, 2, 3, 4

MODIFIERS = {'ctrl': CTRL, 'control': CTRL, 'shift': SHIFT, 'alt': ALT, 'opt': ALT, 'option': ALT,
             'cmd': GUI, 'command': GUI, 'gui': GUI, 'win': GUI}
NAMED_KEYS = {
    'enter': 0x28, 'return': 0x28, 'esc': 0x29, 'escape': 0x29, 'backspace': 0x2A, 'tab': 0x2B,
    'space': 0x2C, 'capslock': 0x39, **{f'f{i}': 0x39 + i for i in range(1, 13)},
    **{f'f{i}': 0x68 + i - 13 for i in range(13, 25)},
    'printscreen': 0x46, 'scrolllock': 0x47, 'pause': 0x48, 'insert': 0x49, 'numlock': 0x53,
    'home': 0x4A, 'pageup': 0x4B, 'delete': 0x4C, 'end': 0x4D, 'pagedown': 0x4E,
    'right': 0x4F, 'left': 0x50, 'down': 0x51, 'up': 0x52,
}
# Consumer usages (0x0C page). Effect on iOS not verified over USB yet.
CONSUMER = {'home': 0x0223, 'volup': 0x00E9, 'voldown': 0x00EA, 'mute': 0x00E2, 'playpause': 0x00CD}

_US_PLAIN = "-=[]\\;'`,./"
_US_SHIFTED = '_+{}|:"~<>?'
_US_CODES = [0x2D, 0x2E, 0x2F, 0x30, 0x31, 0x33, 0x34, 0x35, 0x36, 0x37, 0x38]

# Turkish Q: Windows KBDTUQ key positions. Not verified on the iPhone "Turkish Q" hardware layout.
_TRQ = {
    '0': (0x27, 0), '\n': (0x28, 0), '\t': (0x2B, 0), ' ': (0x2C, 0),
    'ı': (0x0C, 0), 'I': (0x0C, SHIFT), 'i': (0x34, 0), 'İ': (0x34, SHIFT),
    'ğ': (0x2F, 0), 'Ğ': (0x2F, SHIFT), 'ü': (0x30, 0), 'Ü': (0x30, SHIFT),
    'ş': (0x33, 0), 'Ş': (0x33, SHIFT), 'ö': (0x36, 0), 'Ö': (0x36, SHIFT),
    'ç': (0x37, 0), 'Ç': (0x37, SHIFT), '.': (0x38, 0), ':': (0x38, SHIFT),
    ',': (0x31, 0), ';': (0x31, SHIFT), '*': (0x2D, 0), '?': (0x2D, SHIFT),
    '-': (0x2E, 0), '_': (0x2E, SHIFT), '"': (0x35, 0),
    '!': (0x1E, SHIFT), "'": (0x1F, SHIFT), '^': (0x20, SHIFT), '+': (0x21, SHIFT), '%': (0x22, SHIFT),
    '&': (0x23, SHIFT), '/': (0x24, SHIFT), '(': (0x25, SHIFT), ')': (0x26, SHIFT), '=': (0x27, SHIFT),
}


def char_to_key(c, layout='us'):
    """Character -> (HID usage, modifiers) or None. HID sends key POSITIONS; the letter
    that appears is decided by the host's keyboard layout setting."""
    if layout == 'trq' and c in _TRQ:
        return _TRQ[c]
    if 'a' <= c <= 'z':
        return 0x04 + ord(c) - ord('a'), 0
    if 'A' <= c <= 'Z':
        return 0x04 + ord(c) - ord('A'), SHIFT
    if '1' <= c <= '9':
        return 0x1E + ord(c) - ord('1'), 0
    if layout == 'trq':
        return None
    special = {'0': 0x27, '\n': 0x28, '\t': 0x2B, ' ': 0x2C}
    if c in special:
        return special[c], 0
    if c in _US_PLAIN:
        return _US_CODES[_US_PLAIN.index(c)], 0
    if c in _US_SHIFTED:
        return _US_CODES[_US_SHIFTED.index(c)], SHIFT
    if c in '!@#$%^&*()':
        i = '!@#$%^&*()'.index(c)
        return (0x27 if i == 9 else 0x1E + i), SHIFT
    return None


def parse_combo(combo):
    """'cmd+h', 'esc', 'cmd+space', 'shift+tab' -> (modifiers, usage)."""
    parts = [p.strip() for p in combo.lower().split('+') if p.strip()]
    if not parts:
        raise ValueError('empty key')
    mod = 0
    for p in parts[:-1]:
        if p not in MODIFIERS:
            raise ValueError(f"unknown modifier '{p}'")
        mod |= MODIFIERS[p]
    last = parts[-1]
    if last in NAMED_KEYS:
        return mod, NAMED_KEYS[last]
    if len(last) == 1 and (k := char_to_key(last)):
        return mod | k[1], k[0]
    raise ValueError(f"unknown key '{last}'")


def frac_to_abs(f):
    return int(round(min(max(float(f), 0.0), 1.0) * ABS_MAX))


def read_password():
    here = os.path.dirname(os.path.abspath(__file__))
    path = os.path.join(here, '..', 'include', 'secrets.h')
    with open(path, encoding='utf-8') as fh:
        m = re.search(r'#define\s+OTA_PASSWORD\s+"([^"]*)"', fh.read())
    if not m:
        raise RuntimeError('OTA_PASSWORD not found in include/secrets.h')
    return m.group(1)


class S2Hid:
    def __init__(self, host='s2hid.local', port=5555, password=None, timeout=10.0):
        self.sock = socket.create_connection((host, port), timeout=timeout)
        self.sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        self._buf = b''
        self._send(f'AUTH {password or read_password()}')
        reply = self._readline()
        if reply != 'OK':
            raise RuntimeError(f'auth failed: {reply}')

    # ---- transport ----
    def _send(self, line):
        self.sock.sendall((line + '\n').encode())

    def _readline(self):
        while b'\n' not in self._buf:
            chunk = self.sock.recv(1024)
            if not chunk:
                raise ConnectionError('board closed the connection')
            self._buf += chunk
        line, self._buf = self._buf.split(b'\n', 1)
        return line.decode(errors='replace').strip()

    def close(self):
        try:
            self.sock.close()
        except OSError:
            pass

    def __enter__(self):
        return self

    def __exit__(self, *exc):
        self.close()

    # ---- primitives ----
    def report(self, rid, data):
        self._send(f'R {rid} {bytes(data).hex()}')

    def delay(self, ms):
        while ms > 0:
            step = min(int(ms), 10000)
            self._send(f'D {step}')
            ms -= step

    def sync(self, timeout=60.0):
        """Wait until the board has executed everything sent so far."""
        self._send('M')
        old = self.sock.gettimeout()
        self.sock.settimeout(timeout)
        try:
            while True:
                line = self._readline()
                if line.startswith('M '):
                    return
                if line.startswith('ERR'):
                    raise RuntimeError(line)
        finally:
            self.sock.settimeout(old)

    def release(self):
        self._send('X')
        while (line := self._readline()) != 'OK':
            if line.startswith('ERR'):
                raise RuntimeError(line)

    def info(self):
        self._send('I')
        while True:
            line = self._readline()
            if line.startswith('{'):
                return json.loads(line)
            if line.startswith('ERR'):
                raise RuntimeError(line)

    # ---- reports ----
    def keyboard(self, mod=0, *codes):
        r = bytearray(8)
        r[0] = mod
        for i, k in enumerate(codes[:6]):
            r[2 + i] = k
        self.report(RID_KEYBOARD, r)

    def mouse(self, buttons=0, dx=0, dy=0, wheel=0):
        dx = max(-32767, min(32767, int(dx))) & 0xFFFF
        dy = max(-32767, min(32767, int(dy))) & 0xFFFF
        w = max(-127, min(127, int(wheel))) & 0xFF
        self.report(RID_MOUSE, bytes([buttons, dx & 0xFF, dx >> 8, dy & 0xFF, dy >> 8, w]))

    def absolute(self, buttons, x, y):
        x = max(0, min(ABS_MAX, int(x)))
        y = max(0, min(ABS_MAX, int(y)))
        self.report(RID_ABS, bytes([buttons, x & 0xFF, x >> 8, y & 0xFF, y >> 8]))

    def consumer(self, usage):
        self.report(RID_CONSUMER, bytes([usage & 0xFF, (usage >> 8) & 0xFF]))

    # ---- gestures (all end with sync) ----
    def key(self, combo, hold_ms=50):
        mod, code = parse_combo(combo)
        self.keyboard(mod, code)
        self.delay(hold_ms)
        self.keyboard(0)
        self.sync()

    def type(self, text, layout='us', press_ms=30, gap_ms=30):
        """Types text; returns the characters that have no key in the layout (skipped)."""
        skipped = []
        for c in text.replace('\r\n', '\n'):
            k = char_to_key(c, layout)
            if k is None:
                skipped.append(c)
                continue
            self.keyboard(k[1], k[0])
            self.delay(press_ms)
            self.keyboard(0)
            self.delay(gap_ms)
        self.sync()
        return skipped

    def move_to(self, fx, fy):
        self.absolute(0, frac_to_abs(fx), frac_to_abs(fy))
        self.sync()

    def tap(self, fx, fy, hold_ms=60, settle_ms=150, button=BTN_LEFT):
        x, y = frac_to_abs(fx), frac_to_abs(fy)
        self.absolute(0, x, y)
        self.delay(settle_ms)  # iOS glides the pointer; an early click lands on the way
        self.absolute(button, x, y)
        self.delay(hold_ms)
        self.absolute(0, x, y)
        self.sync()

    def long_press(self, fx, fy, hold_ms=800):
        self.tap(fx, fy, hold_ms=hold_ms)

    def scroll(self, fx, fy, notches):
        """notches > 0 scrolls content down (iOS natural scrolling, measured over BLE)."""
        self.absolute(0, frac_to_abs(fx), frac_to_abs(fy))
        self.delay(60)
        step = 1 if notches > 0 else -1
        for _ in range(abs(int(notches))):
            self.mouse(0, 0, 0, step)
            self.delay(40)
        self.sync()

    def drag(self, fx1, fy1, fx2, fy2, duration_ms=400):
        steps = max(8, min(120, duration_ms // 15))
        x, y = frac_to_abs(fx1), frac_to_abs(fy1)
        self.absolute(0, x, y)
        self.delay(40)
        self.absolute(BTN_LEFT, x, y)
        self.delay(60)
        for i in range(1, steps + 1):
            t = i / steps
            x = frac_to_abs(fx1 + (fx2 - fx1) * t)
            y = frac_to_abs(fy1 + (fy2 - fy1) * t)
            self.absolute(BTN_LEFT, x, y)
            self.delay(max(1, duration_ms // steps))
        self.delay(60)
        self.absolute(0, x, y)
        self.sync()

    def move(self, dx, dy):
        self.mouse(0, dx, dy, 0)
        self.sync()

    def click(self, button=BTN_LEFT, hold_ms=60):
        self.mouse(button)
        self.delay(hold_ms)
        self.mouse(0)
        self.sync()

    def press_consumer(self, usage, hold_ms=50):
        self.consumer(usage)
        self.delay(hold_ms)
        self.consumer(0)
        self.sync()


def main():
    ap = argparse.ArgumentParser(description='S2HID USB HID pipe client')
    ap.add_argument('--host', default='s2hid.local')
    ap.add_argument('--port', type=int, default=5555)
    ap.add_argument('--password', default=None, help='default: OTA_PASSWORD from include/secrets.h')
    sub = ap.add_subparsers(dest='cmd', required=True)
    sub.add_parser('info')
    sub.add_parser('release')
    p = sub.add_parser('key'); p.add_argument('combo')
    p = sub.add_parser('type'); p.add_argument('text'); p.add_argument('--layout', choices=['us', 'trq'], default='us')
    p = sub.add_parser('tap'); p.add_argument('x', type=float); p.add_argument('y', type=float)
    p = sub.add_parser('long'); p.add_argument('x', type=float); p.add_argument('y', type=float)
    p.add_argument('ms', type=int, nargs='?', default=800)
    p = sub.add_parser('scroll'); p.add_argument('x', type=float); p.add_argument('y', type=float)
    p.add_argument('n', type=int)
    p = sub.add_parser('drag')
    for a in ('x1', 'y1', 'x2', 'y2'):
        p.add_argument(a, type=float)
    p.add_argument('ms', type=int, nargs='?', default=400)
    p = sub.add_parser('pointer'); p.add_argument('x', type=float); p.add_argument('y', type=float)
    p = sub.add_parser('move'); p.add_argument('dx', type=int); p.add_argument('dy', type=int)
    p = sub.add_parser('click'); p.add_argument('button', nargs='?', default='left', choices=['left', 'right', 'middle'])
    p = sub.add_parser('consumer'); p.add_argument('usage', help='name (home, volup, ...) or number')
    p = sub.add_parser('raw'); p.add_argument('id', type=int); p.add_argument('hex')
    a = ap.parse_args()

    with S2Hid(a.host, a.port, a.password) as h:
        if a.cmd == 'info':
            print(json.dumps(h.info(), indent=1))
        elif a.cmd == 'release':
            h.release()
        elif a.cmd == 'key':
            h.key(a.combo)
        elif a.cmd == 'type':
            skipped = h.type(a.text, a.layout)
            if skipped:
                print('skipped (no key in layout):', ' '.join(dict.fromkeys(skipped)), file=sys.stderr)
        elif a.cmd == 'tap':
            h.tap(a.x, a.y)
        elif a.cmd == 'long':
            h.long_press(a.x, a.y, a.ms)
        elif a.cmd == 'scroll':
            h.scroll(a.x, a.y, a.n)
        elif a.cmd == 'drag':
            h.drag(a.x1, a.y1, a.x2, a.y2, a.ms)
        elif a.cmd == 'pointer':
            h.move_to(a.x, a.y)
        elif a.cmd == 'move':
            h.move(a.dx, a.dy)
        elif a.cmd == 'click':
            h.click({'left': BTN_LEFT, 'right': BTN_RIGHT, 'middle': BTN_MIDDLE}[a.button])
        elif a.cmd == 'consumer':
            usage = CONSUMER.get(a.usage.lower()) or int(a.usage, 0)
            h.press_consumer(usage)
        elif a.cmd == 'raw':
            h.report(a.id, bytes.fromhex(a.hex))
            h.sync()
    return 0


if __name__ == '__main__':
    sys.exit(main())
