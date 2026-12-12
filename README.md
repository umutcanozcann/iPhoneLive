# iPhoneLive

Tools for live, on-device iPhone examination through USB peripherals emulated
by an ESP32-S2, controlled from a PC over Wi-Fi.

## Components
| Folder | Description | Status |
|---|---|---|
| [`esp32s2_hid/`](esp32s2_hid/) | ESP32-S2 firmware: USB keyboard/mouse/consumer HID driven over Wi-Fi, Wi-Fi OTA with rollback; PC client `tools/s2hid.py` | HID pipe (tested on Windows, not yet on iPhone) |
| USB Ethernet | ESP32-S2 USB NCM device bridged over Wi-Fi | planned |
| PC counterpart | Program that bridges the ESP32-S2 USB Ethernet link over Wi-Fi | planned |

See each folder's README for build and usage instructions.
