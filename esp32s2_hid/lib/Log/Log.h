#pragma once
// Small logger: keeps the last few KB in RAM (served at /log over Wi-Fi, because the
// USB serial port is optional and absent when the board is plugged into a phone) and
// mirrors every line to an optional Print sink such as a USB CDC port.
#include <Arduino.h>

namespace Log {
void attach(Print *sink);  // nullptr detaches
void printf(const char *fmt, ...) __attribute__((format(printf, 1, 2)));
String dump();             // oldest first
}
