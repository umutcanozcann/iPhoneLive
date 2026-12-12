#!/usr/bin/env python3
"""One logged HID action on the USB host + a mirror screenshot after it.
Appends a row (local time, action, parameters, screenshot, SHA-256) to a Markdown log.

    python hid_step.py --log run.md --shot step.png pointer 0.5 0.5
    python hid_step.py --log run.md --shot step.png tap 0.5 0.83
    python hid_step.py --log run.md --shot step.png key esc
"""
import argparse
import datetime as dt
import hashlib
import os
import subprocess
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import s2hid  # noqa: E402


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--host', default='s2hid.local')
    ap.add_argument('--log', required=True)
    ap.add_argument('--shot', required=True)
    ap.add_argument('--wait', type=float, default=1.2, help='seconds before the screenshot (mirror lags ~1 s)')
    ap.add_argument('action', choices=['pointer', 'tap', 'key', 'scroll', 'none'])
    ap.add_argument('args', nargs='*')
    a = ap.parse_args()

    t = dt.datetime.now().astimezone()
    with s2hid.S2Hid(a.host) as h:
        if a.action == 'pointer':
            h.move_to(float(a.args[0]), float(a.args[1]))
        elif a.action == 'tap':
            h.tap(float(a.args[0]), float(a.args[1]))
        elif a.action == 'key':
            h.key(a.args[0])
        elif a.action == 'scroll':
            h.scroll(float(a.args[0]), float(a.args[1]), int(a.args[2]))
    time.sleep(a.wait)
    here = os.path.dirname(os.path.abspath(__file__))
    subprocess.run([sys.executable, '-I', os.path.join(here, 'mirror_shot.py'), a.shot], check=True,
                   capture_output=True)
    sha = hashlib.sha256(open(a.shot, 'rb').read()).hexdigest()
    new = not os.path.exists(a.log)
    with open(a.log, 'a', encoding='utf-8') as f:
        if new:
            f.write('| Local time | Action | Parameters | Screenshot | SHA-256 |\n|---|---|---|---|---|\n')
        f.write(f"| {t:%Y-%m-%d %H:%M:%S.%f}"[:-3] + f" | {a.action} | {' '.join(a.args)} | "
                f"{os.path.basename(a.shot)} | {sha} |\n")
    print(f'{t:%H:%M:%S} {a.action} {" ".join(a.args)} -> {a.shot}')
    return 0


if __name__ == '__main__':
    sys.exit(main())
