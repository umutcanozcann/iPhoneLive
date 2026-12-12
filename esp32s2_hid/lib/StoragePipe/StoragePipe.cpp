#include "StoragePipe.h"

#include <USB.h>
#include <USBMSC.h>
#include <errno.h>
#include <lwip/sockets.h>

#include <atomic>

#include "Log.h"
#include "OtaService.h"
#include "config.h"
#include "tusb.h"

#ifndef MSC_TCP_PORT
#define MSC_TCP_PORT 5557
#endif
#ifndef MSC_BLOCK_COUNT
#define MSC_BLOCK_COUNT (2u * 1024u * 1024u * 2u)  // 2 GiB of 512-byte blocks
#endif
#ifndef MSC_IO_TIMEOUT_MS
#define MSC_IO_TIMEOUT_MS 5000
#endif

namespace {

constexpr uint16_t kBlockSize = 512;

USBMSC *gMsc = nullptr;
int gListen = -1;
std::atomic<int> gClient{-1};

struct Req {
  char type;  // 'R' or 'W'
  uint32_t lba, offset, len;
  uint8_t *buf;
};
QueueHandle_t gReqQ = nullptr;
SemaphoreHandle_t gIoLock = nullptr;  // one user of the socket at a time (worker or liveness check)
uint32_t gSeq = 0;

std::atomic<uint32_t> gReads{0}, gWrites{0}, gErrors{0}, gReadBytes{0}, gWriteBytes{0};
std::atomic<bool> gAttachPending{false}, gDetachPending{false}, gEjected{false}, gReenumerate{false};
uint32_t gLastVolume = 0;  // volume id of the image the host has seen since boot (0 = none)
uint32_t gBlockCount = MSC_BLOCK_COUNT;  // current capacity; the PC may set another one
std::atomic<bool> gResize{false};

// ---- MSC callbacks (USB task): queue the request and return at once ----
int32_t queueIo(char type, uint32_t lba, uint32_t offset, uint8_t *buf, uint32_t len) {
  if (gClient < 0) return -1;
  Req r{type, lba, offset, len, buf};
  if (xQueueSend(gReqQ, &r, 0) != pdTRUE) return -1;
  return -2;  // TUD_MSC_RET_ASYNC: the worker calls tud_msc_async_io_done()
}

int32_t onRead(uint32_t lba, uint32_t offset, void *buffer, uint32_t bufsize) {
  return queueIo('R', lba, offset, (uint8_t *)buffer, bufsize);
}

int32_t onWrite(uint32_t lba, uint32_t offset, uint8_t *buffer, uint32_t bufsize) {
  return queueIo('W', lba, offset, buffer, bufsize);
}

bool onStartStop(uint8_t power, bool start, bool loadEject) {
  if (loadEject && !start) gEjected = true;
  return true;
}

// ---- socket helpers (worker task) ----
bool sendAll(int fd, const void *data, size_t len) {
  const uint8_t *p = (const uint8_t *)data;
  while (len > 0) {
    int n = send(fd, p, len, 0);
    if (n <= 0) return false;
    p += n;
    len -= n;
  }
  return true;
}

bool recvAll(int fd, void *data, size_t len) {
  uint8_t *p = (uint8_t *)data;
  while (len > 0) {
    int n = recv(fd, p, len, 0);
    if (n <= 0) return false;  // timeout (SO_RCVTIMEO), close or error
    p += n;
    len -= n;
  }
  return true;
}

void put32(uint8_t *p, uint32_t v) { p[0] = v; p[1] = v >> 8; p[2] = v >> 16; p[3] = v >> 24; }
uint32_t get32(const uint8_t *p) { return p[0] | (p[1] << 8) | (p[2] << 16) | ((uint32_t)p[3] << 24); }

void dropClient(const char *why) {
  int fd = gClient.exchange(-1);
  if (fd >= 0) {
    close(fd);
    gDetachPending = true;
    Log::printf("[MSC] PC end closed (%s)", why);
  }
}

// Performs one request against the PC; returns bytes done or -1. Exactly one completion
// per request is made by the caller, whatever happens here.
int32_t doIo(const Req &r) {
  int fd = gClient;
  if (fd < 0) return -1;
  uint8_t h[20] = {0};
  h[0] = r.type;
  uint32_t seq = ++gSeq;
  put32(h + 4, seq);
  put32(h + 8, r.lba);
  put32(h + 12, r.offset);
  put32(h + 16, r.len);
  if (!sendAll(fd, h, sizeof(h)) || (r.type == 'W' && !sendAll(fd, r.buf, r.len))) {
    dropClient("send failed");
    return -1;
  }
  uint8_t a[12];
  if (!recvAll(fd, a, sizeof(a))) {
    dropClient("no reply");
    return -1;
  }
  uint32_t aseq = get32(a + 4), alen = get32(a + 8);
  if (aseq != seq || a[0] != (r.type == 'R' ? 'r' : 'w')) {
    dropClient("protocol error");
    return -1;
  }
  if (a[1] != 0) return -1;  // the PC reports an I/O error; no data follows
  if (r.type == 'R') {
    if (alen != r.len || !recvAll(fd, r.buf, alen)) {
      dropClient("short read");
      return -1;
    }
  }
  return (int32_t)r.len;
}

void workerTask(void *) {
  Req r;
  for (;;) {
    if (xQueueReceive(gReqQ, &r, portMAX_DELAY) != pdTRUE) continue;
    xSemaphoreTake(gIoLock, portMAX_DELAY);
    int32_t n = doIo(r);
    xSemaphoreGive(gIoLock);
    if (n < 0) {
      gErrors++;
    } else if (r.type == 'R') {
      gReads++;
      gReadBytes += n;
    } else {
      gWrites++;
      gWriteBytes += n;
    }
    tud_msc_async_io_done(n, false);  // exactly once per request
  }
}

void acceptTask(void *) {
  for (;;) {
    sockaddr_in from{};
    socklen_t fl = sizeof(from);
    int fd = accept(gListen, (sockaddr *)&from, &fl);
    if (fd < 0) {
      vTaskDelay(pdMS_TO_TICKS(100));
      continue;
    }
    // A connection while another PC end exists is not refused before it has authenticated:
    // after a Wi-Fi outage the old socket can stay half-open here for ever (see below).
    timeval tv{MSC_IO_TIMEOUT_MS / 1000, (MSC_IO_TIMEOUT_MS % 1000) * 1000};
    setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, sizeof(tv));
    setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &tv, sizeof(tv));  // a stuck peer must not block send()
    int one = 1;
    setsockopt(fd, IPPROTO_TCP, TCP_NODELAY, &one, sizeof(one));
    // text handshake: AUTH <password>
    char line[96];
    size_t n = 0;
    while (n < sizeof(line) - 1) {
      char c;
      if (recv(fd, &c, 1, 0) != 1) break;
      if (c == '\n') break;
      if (c != '\r') line[n++] = c;
    }
    line[n] = 0;
    // "AUTH <password> [volume id in hex]"
    const char *prefix = "AUTH " OTA_PASSWORD;
    size_t plen = strlen(prefix);
    if (strncmp(line, prefix, plen) != 0 || (line[plen] != 0 && line[plen] != ' ')) {
      const char *bad = "ERR auth\n";
      send(fd, bad, strlen(bad), 0);
      close(fd);
      Log::printf("[MSC] rejected a client (bad auth)");
      continue;
    }
    if (gClient >= 0) {
      // An authenticated PC end replaces the old one (whose FIN/RST may have been lost in a
      // Wi-Fi outage, leaving it half-open). Wait for the worker to finish its request.
      if (xSemaphoreTake(gIoLock, pdMS_TO_TICKS(2 * MSC_IO_TIMEOUT_MS + 1000)) == pdTRUE) {
        dropClient("replaced by an authenticated client");
        xSemaphoreGive(gIoLock);
      } else {
        const char *busy = "ERR busy\n";
        send(fd, busy, strlen(busy), 0);
        close(fd);
        Log::printf("[MSC] new PC end refused: old one is stuck in a request");
        continue;
      }
    }
    char *rest = nullptr;
    uint32_t vol = line[plen] == ' ' ? strtoul(line + plen + 1, &rest, 16) : 0;
    // optional drive size in blocks (decimal): the PC decides the capacity of its image
    uint32_t blocks = rest && *rest == ' ' ? strtoul(rest + 1, nullptr, 10) : 0;
    if (blocks >= 65536 && blocks != gBlockCount) {
      gBlockCount = blocks;
      gResize = true;
    }
    // A different disk image than the one the host already read in this boot: the host
    // (iOS) keeps its cached FAT across a medium change of the same size and would write
    // the new image using the old layout. Re-enumerate USB so it drops the cache.
    if (vol != 0 && gLastVolume != 0 && vol != gLastVolume) gReenumerate = true;
    gLastVolume = vol != 0 ? vol : 0xFFFFFFFFu;  // a client without an id: "some image, unknown which"
    char ok[48];
    snprintf(ok, sizeof(ok), "OK %u %u\n", (unsigned)gBlockCount, (unsigned)kBlockSize);
    send(fd, ok, strlen(ok), 0);
    gClient = fd;
    gAttachPending = true;
    char ip[16];
    inet_ntoa_r(from.sin_addr, ip, sizeof(ip));
    Log::printf("[MSC] PC end connected from %s", ip);
  }
}

String infoFields() {
  String s;
  s += "\"msc_pc\":" + String(gClient >= 0 ? "true" : "false");
  s += ",\"msc_reads\":" + String(gReads.load());
  s += ",\"msc_writes\":" + String(gWrites.load());
  s += ",\"msc_read_bytes\":" + String(gReadBytes.load());
  s += ",\"msc_write_bytes\":" + String(gWriteBytes.load());
  s += ",\"msc_errors\":" + String(gErrors.load());
  return s;
}

}  // namespace

// SYNCHRONIZE CACHE: every write completes only after the PC has written it, so report
// success instead of the core's "invalid command" (hosts send it after writing).
extern "C" int32_t __real_tud_msc_scsi_cb(uint8_t lun, uint8_t const scsi_cmd[16], void *buffer, uint16_t bufsize);
extern "C" int32_t __wrap_tud_msc_scsi_cb(uint8_t lun, uint8_t const scsi_cmd[16], void *buffer, uint16_t bufsize) {
  if (scsi_cmd[0] == 0x35 || scsi_cmd[0] == 0x91) return 0;  // SYNCHRONIZE CACHE (10) / (16)
  return __real_tud_msc_scsi_cb(lun, scsi_cmd, buffer, bufsize);
}

namespace StoragePipe {

void begin() {
  gReqQ = xQueueCreate(4, sizeof(Req));
  gIoLock = xSemaphoreCreateMutex();
  gMsc = new USBMSC();  // registers the interface; must exist before USB.begin()
  gMsc->vendorID("S2HID");
  gMsc->productID("Session drive");
  gMsc->productRevision("1.0");
  gMsc->onRead(onRead);
  gMsc->onWrite(onWrite);
  gMsc->onStartStop(onStartStop);
  gMsc->mediaPresent(false);
  gMsc->begin(MSC_BLOCK_COUNT, kBlockSize);

  gListen = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
  sockaddr_in addr{};
  addr.sin_family = AF_INET;
  addr.sin_port = htons(MSC_TCP_PORT);
  addr.sin_addr.s_addr = htonl(INADDR_ANY);
  if (gListen < 0 || bind(gListen, (sockaddr *)&addr, sizeof(addr)) < 0 || listen(gListen, 1) < 0) {
    Log::printf("[MSC] ERROR: TCP port %d failed", MSC_TCP_PORT);
  } else {
    xTaskCreate(acceptTask, "msc_accept", 4096, nullptr, 3, nullptr);
    xTaskCreate(workerTask, "msc_io", 4096, nullptr, 4, nullptr);
  }
  OtaService::addInfo(infoFields);
  Log::printf("[MSC] session drive ready: %u blocks x %u B, TCP port %d", (unsigned)MSC_BLOCK_COUNT,
              (unsigned)kBlockSize, MSC_TCP_PORT);
}

void loop() {
  // detach before attach: a quick reconnect must end with the medium present
  if (gDetachPending.exchange(false)) {
    gMsc->mediaPresent(false);
    Log::printf("[MSC] medium removed");
  }
  if (gAttachPending.exchange(false)) {
    gEjected = false;
    if (gResize.exchange(false)) {
      gMsc->begin(gBlockCount, kBlockSize);  // READ CAPACITY now reports the PC's size
      Log::printf("[MSC] capacity %u blocks (%u MiB)", (unsigned)gBlockCount, (unsigned)(gBlockCount / 2048));
    }
    if (gReenumerate.exchange(false)) {
      // Short USB disconnect: the host forgets the old disk (HID and Ethernet blink too).
      Log::printf("[MSC] different disk image: re-enumerating USB");
      tud_disconnect();
      delay(800);
      tud_connect();
    }
    gMsc->mediaPresent(true);
    // UNIT ATTENTION "not ready to ready change": the host re-reads the new medium
    tud_msc_set_sense(0, SCSI_SENSE_UNIT_ATTENTION, 0x28, 0x00);
    Log::printf("[MSC] medium present");
  }
  if (gEjected.exchange(false)) Log::printf("[MSC] host ejected the drive");
  // The PC end may vanish while the drive is idle: peek at the socket once a second.
  static uint32_t lastCheck = 0;
  if (gClient >= 0 && millis() - lastCheck > 1000 && xSemaphoreTake(gIoLock, 0) == pdTRUE) {
    lastCheck = millis();
    uint8_t b;
    int fd = gClient;
    int r = fd >= 0 ? recv(fd, &b, 1, MSG_PEEK | MSG_DONTWAIT) : -1;
    if (fd >= 0 && (r == 0 || (r < 0 && errno != EWOULDBLOCK && errno != EAGAIN))) dropClient("connection lost");
    xSemaphoreGive(gIoLock);
  }
}

}  // namespace StoragePipe
