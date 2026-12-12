#pragma once
// USB HID "dumb pipe": the PC sends raw HID reports and delays over Wi-Fi, the board
// replays them on USB with device-side timing. Key maps and gestures live on the PC.
//
// One HID interface, four report IDs (same layout as the BLE HID server that was
// verified on an iPhone):
//   1 keyboard      8 bytes: modifiers, reserved, 6 key codes
//   2 mouse (rel)   6 bytes: buttons, dx (int16 LE), dy (int16 LE), wheel (int8)
//   3 consumer      2 bytes: 16-bit usage (LE), 0 = release
//   4 mouse (abs)   5 bytes: buttons, x (0..32767 LE), y (0..32767 LE)
//
// Command lines (TCP port HID_TCP_PORT after "AUTH <password>", or POST /hid body):
//   R <id> <hex>   queue a report       D <ms>   queue a delay (0..10000)
//   M              queue a marker; "M <n>" is sent back when everything before it ran
//   X              clear the queue and release every key/button
//   I              info (JSON)          P        ping -> "PONG"
#include <Arduino.h>

namespace HidPipe {
void begin();   // call before USB.begin(): registers the HID interface
void loop();    // call from loop(): TCP server, hold timeout
}
