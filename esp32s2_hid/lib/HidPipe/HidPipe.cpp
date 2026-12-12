#include "HidPipe.h"

#include <USB.h>
#include <USBHID.h>
#include <WiFi.h>

#include <errno.h>
#include <lwip/sockets.h>

#include <atomic>

#include "Log.h"
#include "OtaService.h"
#include "config.h"
#include "tusb.h"

#ifndef HID_TCP_PORT
#define HID_TCP_PORT 5555
#endif
#ifndef HID_HOLD_TIMEOUT_MS
#define HID_HOLD_TIMEOUT_MS 15000  // release held keys/buttons after this much silence
#endif
#ifndef HID_QUEUE_LEN
#define HID_QUEUE_LEN 512
#endif

namespace {

enum : uint8_t { RID_KEYBOARD = 1, RID_MOUSE = 2, RID_CONSUMER = 3, RID_ABS = 4, RID_MAX = 4 };
const uint8_t kReportLen[RID_MAX + 1] = {0, 8, 6, 2, 5};
constexpr uint32_t kMaxDelayMs = 10000;

// Same report map as the BLE HID server verified on an iPhone (IDs 1-4).
const uint8_t kReportMap[] = {
    // Keyboard (ID 1): modifiers, reserved, 6 keys
    0x05, 0x01, 0x09, 0x06, 0xA1, 0x01, 0x85, RID_KEYBOARD,
    0x05, 0x07, 0x19, 0xE0, 0x29, 0xE7, 0x15, 0x00, 0x25, 0x01, 0x75, 0x01, 0x95, 0x08, 0x81, 0x02,
    0x95, 0x01, 0x75, 0x08, 0x81, 0x01,
    0x95, 0x06, 0x75, 0x08, 0x15, 0x00, 0x25, 0x65, 0x05, 0x07, 0x19, 0x00, 0x29, 0x65, 0x81, 0x00,
    0xC0,
    // Relative mouse (ID 2): 3 buttons, dx/dy 16 bit, wheel
    0x05, 0x01, 0x09, 0x02, 0xA1, 0x01, 0x85, RID_MOUSE, 0x09, 0x01, 0xA1, 0x00,
    0x05, 0x09, 0x19, 0x01, 0x29, 0x03, 0x15, 0x00, 0x25, 0x01, 0x95, 0x03, 0x75, 0x01, 0x81, 0x02,
    0x95, 0x01, 0x75, 0x05, 0x81, 0x01,
    0x05, 0x01, 0x09, 0x30, 0x09, 0x31, 0x16, 0x01, 0x80, 0x26, 0xFF, 0x7F, 0x75, 0x10, 0x95, 0x02, 0x81, 0x06,
    0x09, 0x38, 0x15, 0x81, 0x25, 0x7F, 0x75, 0x08, 0x95, 0x01, 0x81, 0x06,
    0xC0, 0xC0,
    // Consumer control (ID 3): one 16-bit usage
    0x05, 0x0C, 0x09, 0x01, 0xA1, 0x01, 0x85, RID_CONSUMER,
    0x15, 0x00, 0x26, 0xFF, 0x03, 0x19, 0x00, 0x2A, 0xFF, 0x03, 0x75, 0x10, 0x95, 0x01, 0x81, 0x00,
    0xC0,
    // Absolute mouse (ID 4): 3 buttons, x/y 0..32767
    0x05, 0x01, 0x09, 0x02, 0xA1, 0x01, 0x85, RID_ABS, 0x09, 0x01, 0xA1, 0x00,
    0x05, 0x09, 0x19, 0x01, 0x29, 0x03, 0x15, 0x00, 0x25, 0x01, 0x95, 0x03, 0x75, 0x01, 0x81, 0x02,
    0x95, 0x01, 0x75, 0x05, 0x81, 0x01,
    0x05, 0x01, 0x09, 0x30, 0x09, 0x31, 0x15, 0x00, 0x26, 0xFF, 0x7F, 0x75, 0x10, 0x95, 0x02, 0x81, 0x02,
    0xC0, 0xC0,
};

class PipeDevice : public USBHIDDevice {
 public:
  USBHID hid;
  PipeDevice() : hid(HID_ITF_PROTOCOL_NONE) { USBHID::addDevice(this, sizeof(kReportMap)); }
  uint16_t _onGetDescriptor(uint8_t *dst) override {
    memcpy(dst, kReportMap, sizeof(kReportMap));
    return sizeof(kReportMap);
  }
};

enum : uint8_t { IT_REPORT, IT_DELAY, IT_MARK };
struct Item {
  uint8_t type;
  uint8_t id;
  uint8_t len;
  uint8_t data[8];
  uint32_t value;  // delay ms or marker number
};

PipeDevice *gDev = nullptr;
QueueHandle_t gQueue = nullptr;
TaskHandle_t gTask = nullptr;

// shared between the TX task and loop()
std::atomic<uint32_t> gDoneMark{0};
std::atomic<uint32_t> gLastActivity{0};
std::atomic<uint32_t> gSent{0}, gFailed{0}, gDropped{0};
std::atomic<bool> gHeld{false};
uint8_t gState[RID_MAX + 1][8] = {};  // last report the host accepted, per ID (TX task writes)

// loop() context only
uint32_t gNextMark = 0;
WiFiServer gServer(HID_TCP_PORT);
WiFiClient gClient;
bool gHasClient = false;  // WiFiClient's operator bool means connected(), not "have a client"
bool gAuthed = false;
String gLine;
uint32_t gPendingMarks[32];
uint8_t gPendingCount = 0;

bool anyHeld() {
  const uint8_t *k = gState[RID_KEYBOARD];
  for (int i = 0; i < 8; i++)
    if (i != 1 && k[i]) return true;
  return gState[RID_MOUSE][0] || gState[RID_CONSUMER][0] || gState[RID_CONSUMER][1] || gState[RID_ABS][0];
}

void sendNow(uint8_t id, const uint8_t *data, uint8_t len) {
  if (!tud_mounted() || tud_suspended()) {
    gDropped++;
    return;
  }
  if (gDev->hid.SendReport(id, data, len, 100)) {
    gSent++;
    memcpy(gState[id], data, len);
    gHeld = anyHeld();
  } else {
    gFailed++;
  }
}

void txTask(void *) {
  Item it;
  for (;;) {
    if (xQueueReceive(gQueue, &it, portMAX_DELAY) != pdTRUE) continue;
    while (OtaService::busy()) vTaskDelay(pdMS_TO_TICKS(50));
    switch (it.type) {
      case IT_REPORT:
        sendNow(it.id, it.data, it.len);
        break;
      case IT_DELAY:
        ulTaskNotifyTake(pdTRUE, 0);                          // drop a stale abort
        ulTaskNotifyTake(pdTRUE, pdMS_TO_TICKS(it.value));    // "X" aborts the wait
        break;
      case IT_MARK:
        gDoneMark = it.value;
        break;
    }
    gLastActivity = millis();
  }
}

bool enqueue(const Item &it, TickType_t wait = 0) { return xQueueSend(gQueue, &it, wait) == pdTRUE; }

bool enqueueReport(uint8_t id, const uint8_t *data, TickType_t wait = 0) {
  Item it = {IT_REPORT, id, kReportLen[id], {0}, 0};
  memcpy(it.data, data, kReportLen[id]);
  return enqueue(it, wait);
}

void releaseAll(const char *why) {
  xQueueReset(gQueue);
  gDoneMark = gNextMark;  // pending markers are cancelled, not lost
  if (gTask) xTaskNotifyGive(gTask);
  uint8_t zero[8] = {0};
  const uint8_t *k = gState[RID_KEYBOARD];
  if (k[0] || k[2] || k[3] || k[4] || k[5] || k[6] || k[7]) enqueueReport(RID_KEYBOARD, zero);
  if (gState[RID_MOUSE][0]) enqueueReport(RID_MOUSE, zero);
  if (gState[RID_CONSUMER][0] || gState[RID_CONSUMER][1]) enqueueReport(RID_CONSUMER, zero);
  if (gState[RID_ABS][0]) {
    uint8_t abs[5] = {0, gState[RID_ABS][1], gState[RID_ABS][2], gState[RID_ABS][3], gState[RID_ABS][4]};
    enqueueReport(RID_ABS, abs);
  }
  Log::printf("[HID] release all (%s)", why);
}

int hexNibble(char c) {
  if (c >= '0' && c <= '9') return c - '0';
  if (c >= 'a' && c <= 'f') return c - 'a' + 10;
  if (c >= 'A' && c <= 'F') return c - 'A' + 10;
  return -1;
}

String infoFields() {
  String s;
  s += "\"usb_mounted\":" + String(tud_mounted() ? "true" : "false");
  s += ",\"usb_suspended\":" + String(tud_suspended() ? "true" : "false");
  s += ",\"hid_ready\":" + String(gDev && gDev->hid.ready() ? "true" : "false");
  s += ",\"hid_client\":" + String(gHasClient && gAuthed ? "true" : "false");
  s += ",\"hid_queue\":" + String(gQueue ? uxQueueMessagesWaiting(gQueue) : 0);
  s += ",\"hid_sent\":" + String(gSent.load());
  s += ",\"hid_failed\":" + String(gFailed.load());
  s += ",\"hid_dropped\":" + String(gDropped.load());
  s += ",\"hid_held\":" + String(gHeld ? "true" : "false");
  return s;
}

// Runs one command line. Returns false with an "ERR ..." reply on error. A queued
// marker is returned in `mark`; `reply` is non-empty when something must be sent now.
bool runCommand(String line, String &reply, uint32_t &mark, TickType_t wait) {
  reply = "";
  mark = 0;
  line.trim();
  if (line.isEmpty()) return true;
  gLastActivity = millis();
  char cmd = toupper(line[0]);
  String arg = line.substring(1);
  arg.trim();

  switch (cmd) {
    case 'R': {
      int sp = arg.indexOf(' ');
      if (sp < 0) {
        reply = "ERR usage: R <id> <hex>";
        return false;
      }
      long id = arg.substring(0, sp).toInt();
      if (id < 1 || id > RID_MAX) {
        reply = "ERR bad report id";
        return false;
      }
      String hex = arg.substring(sp + 1);
      hex.replace(" ", "");
      if (hex.length() != (unsigned)kReportLen[id] * 2) {
        reply = "ERR report " + String(id) + " needs " + String(kReportLen[id]) + " bytes";
        return false;
      }
      uint8_t data[8] = {0};
      for (int i = 0; i < kReportLen[id]; i++) {
        int hi = hexNibble(hex[2 * i]), lo = hexNibble(hex[2 * i + 1]);
        if (hi < 0 || lo < 0) {
          reply = "ERR bad hex";
          return false;
        }
        data[i] = (hi << 4) | lo;
      }
      if (!enqueueReport(id, data, wait)) {
        reply = "ERR queue full";
        return false;
      }
      return true;
    }
    case 'D': {
      long ms = arg.toInt();
      if (ms < 0 || ms > (long)kMaxDelayMs) {
        reply = "ERR delay out of range";
        return false;
      }
      Item it = {IT_DELAY, 0, 0, {0}, (uint32_t)ms};
      if (!enqueue(it, wait)) {
        reply = "ERR queue full";
        return false;
      }
      return true;
    }
    case 'M': {
      Item it = {IT_MARK, 0, 0, {0}, gNextMark + 1};
      if (!enqueue(it, wait)) {
        reply = "ERR queue full";
        return false;
      }
      mark = ++gNextMark;
      return true;
    }
    case 'X':
      releaseAll("command");
      reply = "OK";
      return true;
    case 'I':
      reply = "{" + infoFields() + "}";
      return true;
    case 'P':
      reply = "PONG";
      return true;
  }
  reply = "ERR unknown command";
  return false;
}

void dropClient(const char *why) {
  if (gAuthed && anyHeld()) releaseAll(why);
  Log::printf("[HID] client closed (%s)", why);
  gClient.stop();
  gClient = WiFiClient();
  gHasClient = false;
  gAuthed = false;
  gLine = "";
  gPendingCount = 0;
}

void handleClientLine(const String &line) {
  if (!gAuthed) {
    if (line == String("AUTH ") + OTA_PASSWORD) {
      gAuthed = true;
      gClient.print("OK\n");
      Log::printf("[HID] client authenticated %s", gClient.remoteIP().toString().c_str());
    } else {
      gClient.print("ERR auth\n");
      dropClient("bad auth");
    }
    return;
  }
  String reply;
  uint32_t mark;
  runCommand(line, reply, mark, 0);
  if (mark) {
    if (gPendingCount < sizeof(gPendingMarks) / sizeof(gPendingMarks[0]))
      gPendingMarks[gPendingCount++] = mark;
    else
      gClient.print("ERR too many pending markers\n");
  }
  if (reply.length()) {
    gClient.print(reply);
    gClient.print('\n');
  }
}

// WiFiClient::connected() does not notice an orderly close (FIN) by the peer, so
// peek at the socket: recv() == 0 means the peer has closed its side.
bool clientAlive() {
  if (!gHasClient || !gClient.connected()) return false;
  if (gClient.available()) return true;
  int fd = gClient.fd();
  if (fd < 0) return false;
  uint8_t b;
  int r = recv(fd, &b, 1, MSG_PEEK | MSG_DONTWAIT);
  if (r == 0) return false;
  if (r < 0 && errno != EWOULDBLOCK && errno != EAGAIN) return false;
  return true;
}

// A second connection while the current client still looks alive. After a Wi-Fi outage
// the old socket can stay half-open on the board for ever (the PC's FIN/RST was lost), so
// refusing newcomers locked the PC out: instead the newcomer waits here, and if it
// authenticates within kPendingAuthMs it replaces the old client.
WiFiClient gPendingClient;
bool gHasPending = false;
String gPendingLine;
uint32_t gPendingSince = 0;
constexpr uint32_t kPendingAuthMs = 5000;

void servicePending() {
  if (!gHasPending) return;
  while (gPendingClient.available()) {
    char c = gPendingClient.read();
    if (c == '\r') continue;
    if (c != '\n') {
      if (gPendingLine.length() < 200) gPendingLine += c;
      continue;
    }
    if (gPendingLine == String("AUTH ") + OTA_PASSWORD) {
      if (gHasClient) dropClient("replaced by an authenticated client");
      gClient = gPendingClient;
      gHasClient = true;
      gAuthed = true;
      gClient.setNoDelay(true);
      gClient.print("OK\n");
      Log::printf("[HID] client connected and authenticated %s (replaced the old one)",
                  gClient.remoteIP().toString().c_str());
    } else {
      gPendingClient.print("ERR auth\n");
      gPendingClient.stop();
      Log::printf("[HID] second client refused (bad auth)");
    }
    gPendingClient = WiFiClient();
    gHasPending = false;
    gPendingLine = "";
    return;
  }
  if (millis() - gPendingSince > kPendingAuthMs || !gPendingClient.connected()) {
    gPendingClient.print("ERR busy\n");
    gPendingClient.stop();
    gPendingClient = WiFiClient();
    gHasPending = false;
    gPendingLine = "";
  }
}

void serviceTcp() {
  if (gServer.hasClient()) {
    WiFiClient incoming = gServer.accept();
    if (clientAlive()) {
      if (gHasPending) {
        incoming.print("ERR busy\n");
        incoming.stop();
      } else {
        gPendingClient = incoming;
        gPendingClient.setNoDelay(true);
        gHasPending = true;
        gPendingLine = "";
        gPendingSince = millis();
        Log::printf("[HID] second client %s, waiting for its AUTH", gPendingClient.remoteIP().toString().c_str());
      }
    } else {
      if (gHasClient) dropClient("replaced by new client");
      gClient = incoming;
      gHasClient = true;
      gClient.setNoDelay(true);
      gAuthed = false;
      gLine = "";
      gPendingCount = 0;
      Log::printf("[HID] client connected %s", gClient.remoteIP().toString().c_str());
    }
  }
  servicePending();
  if (!gHasClient) return;
  if (!clientAlive()) {
    dropClient("disconnected");
    return;
  }
  // Backpressure: stop reading while the queue is nearly full; TCP holds the rest.
  while (gClient.available() && uxQueueSpacesAvailable(gQueue) > 4) {
    char c = gClient.read();
    if (c == '\r') continue;
    if (c == '\n') {
      String line = gLine;
      gLine = "";
      handleClientLine(line);
      if (!gHasClient) return;
    } else if (gLine.length() < 200) {
      gLine += c;
    } else {
      gClient.print("ERR line too long\n");
      gLine = "";
    }
  }
  // Report markers that have been reached (in order).
  uint8_t done = 0;
  while (done < gPendingCount && gPendingMarks[done] <= gDoneMark) {
    gClient.printf("M %u\n", (unsigned)gPendingMarks[done]);
    done++;
  }
  if (done) {
    memmove(gPendingMarks, gPendingMarks + done, (gPendingCount - done) * sizeof(uint32_t));
    gPendingCount -= done;
  }
}

void handleHttp() {
  if (!OtaService::authorized()) return;
  WebServer &web = OtaService::web();
  String body = web.arg("plain");
  int start = 0, lines = 0;
  String reply;
  uint32_t mark = 0;
  while (start <= (int)body.length()) {
    int end = body.indexOf('\n', start);
    if (end < 0) end = body.length();
    String line = body.substring(start, end);
    start = end + 1;
    feedLoopWDT();
    uint32_t m;
    if (!runCommand(line, reply, m, pdMS_TO_TICKS(2000))) {
      web.send(400, "text/plain", reply + " (line " + String(lines + 1) + ")\n");
      return;
    }
    lines++;
  }
  runCommand("M", reply, mark, pdMS_TO_TICKS(2000));
  uint32_t t0 = millis();
  while (mark && gDoneMark < mark && millis() - t0 < 15000) {
    feedLoopWDT();
    delay(2);
  }
  if (mark && gDoneMark < mark) {
    web.send(504, "text/plain", "TIMEOUT (still queued)\n");
    return;
  }
  web.send(200, "text/plain", "OK " + String(lines) + " lines\n");
}

}  // namespace

namespace HidPipe {

void begin() {
  gDev = new PipeDevice();
  gDev->hid.begin();
  gQueue = xQueueCreate(HID_QUEUE_LEN, sizeof(Item));
  xTaskCreate(txTask, "hid_tx", 4096, nullptr, 2, &gTask);
  gServer.begin();
  gServer.setNoDelay(true);
  OtaService::web().on("/hid", HTTP_POST, handleHttp);
  OtaService::addInfo(infoFields);
  Log::printf("[HID] pipe ready, TCP port %d, report map %u bytes", HID_TCP_PORT, (unsigned)sizeof(kReportMap));
}

void loop() {
  serviceTcp();
  uint32_t last = gLastActivity;  // read before millis(): the TX task may update it in between
  if (gHeld && gQueue && uxQueueMessagesWaiting(gQueue) == 0 &&
      (int32_t)(millis() - last) > HID_HOLD_TIMEOUT_MS) {
    releaseAll("hold timeout");
    gLastActivity = millis();
  }
}

}  // namespace HidPipe
