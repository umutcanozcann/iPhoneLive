#include "Log.h"

#include <stdarg.h>

namespace {
constexpr size_t kRingSize = 4096;
char gRing[kRingSize];
size_t gHead = 0;      // next write position
bool gWrapped = false;
Print *gSink = nullptr;
portMUX_TYPE gMux = portMUX_INITIALIZER_UNLOCKED;

void ringPut(const char *s, size_t n) {
  portENTER_CRITICAL(&gMux);
  for (size_t i = 0; i < n; i++) {
    gRing[gHead++] = s[i];
    if (gHead == kRingSize) {
      gHead = 0;
      gWrapped = true;
    }
  }
  portEXIT_CRITICAL(&gMux);
}
}  // namespace

namespace Log {

void attach(Print *sink) { gSink = sink; }

void printf(const char *fmt, ...) {
  char line[256];
  int n = snprintf(line, sizeof(line), "%9.3f ", millis() / 1000.0);
  va_list ap;
  va_start(ap, fmt);
  int m = vsnprintf(line + n, sizeof(line) - n, fmt, ap);
  va_end(ap);
  size_t len = n + (m < 0 ? 0 : (size_t)m);
  if (len >= sizeof(line)) len = sizeof(line) - 1;
  if (len == 0 || line[len - 1] != '\n') {
    if (len >= sizeof(line) - 1) len = sizeof(line) - 2;
    line[len++] = '\n';
    line[len] = 0;
  }
  ringPut(line, len);
  if (gSink) gSink->write((const uint8_t *)line, len);
}

String dump() {
  String out;
  portENTER_CRITICAL(&gMux);
  size_t head = gHead;
  bool wrapped = gWrapped;
  portEXIT_CRITICAL(&gMux);
  out.reserve(wrapped ? kRingSize : head);
  if (wrapped) {
    size_t start = head;
    // skip the partial first line
    while (start < kRingSize && gRing[start] != '\n') start++;
    for (size_t i = start + 1; i < kRingSize; i++) out += gRing[i];
  }
  for (size_t i = 0; i < head; i++) out += gRing[i];
  return out;
}

}  // namespace Log
