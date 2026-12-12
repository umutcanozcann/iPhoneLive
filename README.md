# iPhoneLive

Tools for live, on-device iPhone examination through USB peripherals emulated
by an ESP32-S2, controlled from a PC over Wi-Fi.

## Components
| Folder | Description | Status |
|---|---|---|
| [`esp32s2_hid/`](esp32s2_hid/) | ESP32-S2 firmware: Wi-Fi OTA base; next USB keyboard/mouse HID and USB Ethernet | OTA base |
| PC counterpart | Program that bridges the ESP32-S2 USB Ethernet link over Wi-Fi | planned |

See each folder's README for build and usage instructions.
