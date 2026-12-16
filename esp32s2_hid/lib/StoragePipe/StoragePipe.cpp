#include "StoragePipe.h"

#include <USB.h>
#include <USBMSC.h>
#include <errno.h>
#include <esp_heap_caps.h>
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
// Read cache in PSRAM: segments of kSegBytes, fetched from the PC in one request each (the
// PC serves at most 64 KB per request). 0 = every 4 KB USB read goes to the PC on its own.
#ifndef MSC_CACHE_SEGMENTS
#if CONFIG_IDF_TARGET_ESP32P4
#define MSC_CACHE_SEGMENTS 32  // 2 MB
#else
#define MSC_CACHE_SEGMENTS 0
#endif
#endif
// Batched writes: the chunks of one SCSI WRITE go to the PC in 64 KB requests without
// waiting for each reply; the command's last chunk completes only when the PC has
// acknowledged all of them, so the host still sees success only for data the PC has written.
#ifndef MSC_WRITE_BATCH
#if CONFIG_IDF_TARGET_ESP32P4
#define MSC_WRITE_BATCH 1
#else
#define MSC_WRITE_BATCH 0
#endif
#endif

extern "C" uint8_t *usb_last_out_buffer(uint8_t ep_addr);  // lib/NetPipe

namespace {

constexpr uint16_t kBlockSize = 512;
constexpr uint32_t kSegBytes = 65536;
constexpr int kSegs = MSC_CACHE_SEGMENTS;

USBMSC *gMsc = nullptr;
int gListen = -1;
std::atomic<int> gClient{-1};

struct Req {
  char type;  // 'R' read, 'W' write, 'P' prefetch (lba = first block of the segment)
  uint32_t lba, offset, len;
  uint8_t *buf;
  bool last;  // 'W': last chunk of its SCSI command (or unknown: treated as last)
};
QueueHandle_t gReqQ = nullptr;
SemaphoreHandle_t gIoLock = nullptr;  // one user of the socket at a time (worker or liveness check)
uint32_t gSeq = 0;

std::atomic<uint32_t> gReads{0}, gWrites{0}, gErrors{0}, gReadBytes{0}, gWriteBytes{0};
std::atomic<uint32_t> gCacheHits{0}, gCacheMisses{0}, gPrefetches{0}, gWriteBatches{0};

// ---- read cache (segments of kSegBytes in PSRAM) ----
struct Seg {
  int32_t idx = -1;  // segment number (byte position / kSegBytes), -1 = empty
  uint32_t len = 0;  // valid bytes (the last segment of the drive may be short)
  uint32_t used = 0;
  uint8_t *data = nullptr;
};
Seg gSeg[kSegs > 0 ? kSegs : 1];
int gSegCount = 0;  // segments actually allocated
SemaphoreHandle_t gCacheLock = nullptr;
std::atomic<uint32_t> gCacheGen{0};  // bumped by every write and reset: a fetch started before is not stored
uint32_t gUseClock = 0;
std::atomic<int32_t> gPrefetchAsked{-1};

// ---- write command tracking (from the SCSI command block, see __wrap_mscd_xfer_cb) ----
volatile uint32_t gCmdWriteTotal = 0;  // data bytes of the current WRITE command, 0 = unknown
volatile uint32_t gCmdWriteDone = 0;

uint64_t capacityBytes();

// Copies [pos, pos+len) from the cache if every byte is there. Called from the USB task.
bool cacheCopy(uint64_t pos, uint8_t *dst, uint32_t len) {
  if (gSegCount == 0 || xSemaphoreTake(gCacheLock, 0) != pdTRUE) return false;
  bool ok = true;
  uint64_t p = pos;
  uint32_t left = len;
  uint8_t *d = dst;
  while (left > 0) {
    int32_t s = (int32_t)(p / kSegBytes);
    uint32_t off = (uint32_t)(p % kSegBytes);
    Seg *hit = nullptr;
    for (int i = 0; i < gSegCount; i++)
      if (gSeg[i].idx == s) hit = &gSeg[i];
    if (!hit || off >= hit->len) {
      ok = false;
      break;
    }
    uint32_t n = hit->len - off < left ? hit->len - off : left;
    memcpy(d, hit->data + off, n);
    hit->used = ++gUseClock;
    d += n;
    p += n;
    left -= n;
  }
  xSemaphoreGive(gCacheLock);
  return ok;
}

bool cached(int32_t s) {
  bool found = false;
  xSemaphoreTake(gCacheLock, portMAX_DELAY);
  for (int i = 0; i < gSegCount; i++)
    if (gSeg[i].idx == s) found = true;
  xSemaphoreGive(gCacheLock);
  return found;
}

void invalidate(uint64_t pos, uint32_t len) {
  if (gSegCount == 0) return;
  gCacheGen++;
  int32_t first = (int32_t)(pos / kSegBytes), last = (int32_t)((pos + len - 1) / kSegBytes);
  xSemaphoreTake(gCacheLock, portMAX_DELAY);
  for (int i = 0; i < gSegCount; i++)
    if (gSeg[i].idx >= first && gSeg[i].idx <= last) gSeg[i].idx = -1;
  xSemaphoreGive(gCacheLock);
}

void clearCache() {
  if (gSegCount == 0) return;
  gCacheGen++;
  xSemaphoreTake(gCacheLock, portMAX_DELAY);
  for (int i = 0; i < gSegCount; i++) gSeg[i].idx = -1;
  xSemaphoreGive(gCacheLock);
  gPrefetchAsked = -1;
}

// Sequential reading: ask the worker for the segment after the one being read.
void maybePrefetch(uint64_t pos) {
  if (gSegCount == 0) return;
  int32_t next = (int32_t)(pos / kSegBytes) + 1;
  if ((uint64_t)next * kSegBytes >= capacityBytes() || cached(next)) return;
  int32_t idle = -1;
  if (!gPrefetchAsked.compare_exchange_strong(idle, next)) return;  // one prefetch queued at a time
  Req r{'P', (uint32_t)((uint64_t)next * kSegBytes / kBlockSize), 0, 0, nullptr, false};
  // keep room for the host's request: the queue holds 4, the host uses 1
  if (uxQueueSpacesAvailable(gReqQ) < 2 || xQueueSend(gReqQ, &r, 0) != pdTRUE) gPrefetchAsked = -1;
}
std::atomic<bool> gAttachPending{false}, gDetachPending{false}, gEjected{false}, gReenumerate{false};
uint32_t gLastVolume = 0;  // volume id of the image the host has seen since boot (0 = none)
uint32_t gBlockCount = MSC_BLOCK_COUNT;  // current capacity; the PC may set another one
std::atomic<bool> gResize{false};

// ---- MSC callbacks (USB task): queue the request and return at once ----
int32_t queueIo(char type, uint32_t lba, uint32_t offset, uint8_t *buf, uint32_t len, bool last = true) {
  if (gClient < 0) return -1;
  Req r{type, lba, offset, len, buf, last};
  if (xQueueSend(gReqQ, &r, 0) != pdTRUE) return -1;
  return -2;  // TUD_MSC_RET_ASYNC: the worker calls tud_msc_async_io_done()
}

int32_t onRead(uint32_t lba, uint32_t offset, void *buffer, uint32_t bufsize) {
  if (gClient < 0) return -1;
  uint64_t pos = (uint64_t)lba * kBlockSize + offset;
  if (cacheCopy(pos, (uint8_t *)buffer, bufsize)) {
    gCacheHits++;
    gReads++;
    gReadBytes += bufsize;
    maybePrefetch(pos + bufsize - 1);
    return (int32_t)bufsize;  // served from PSRAM, no Wi-Fi round trip
  }
  return queueIo('R', lba, offset, (uint8_t *)buffer, bufsize);
}

int32_t onWrite(uint32_t lba, uint32_t offset, uint8_t *buffer, uint32_t bufsize) {
  if (gClient < 0) return -1;
  invalidate((uint64_t)lba * kBlockSize + offset, bufsize);
  bool last = true;
  if (MSC_WRITE_BATCH && gCmdWriteTotal > 0) {
    gCmdWriteDone = gCmdWriteDone + bufsize;
    last = gCmdWriteDone >= gCmdWriteTotal;
  }
  return queueIo('W', lba, offset, buffer, bufsize, last);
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

std::atomic<bool> gWorkerReset{false};  // the worker drops its write batch state

void dropClient(const char *why) {
  int fd = gClient.exchange(-1);
  if (fd >= 0) {
    close(fd);
    gDetachPending = true;
    gWorkerReset = true;
    clearCache();
    Log::printf("[MSC] PC end closed (%s)", why);
  }
}

uint64_t capacityBytes() { return (uint64_t)gBlockCount * kBlockSize; }

// ---- batched writes (worker task only) ----
uint8_t *gBatch = nullptr;
uint64_t gBatchPos = 0;
uint32_t gBatchLen = 0;
uint32_t gOutstanding = 0, gFirstSeq = 0;  // write requests sent whose replies are not read yet
bool gBatchFailed = false;

bool sendWriteRequest(int fd, uint64_t pos, const uint8_t *data, uint32_t len) {
  uint8_t h[20] = {0};
  h[0] = 'W';
  uint32_t seq = ++gSeq;
  put32(h + 4, seq);
  put32(h + 8, (uint32_t)(pos / kBlockSize));
  put32(h + 12, (uint32_t)(pos % kBlockSize));
  put32(h + 16, len);
  if (!sendAll(fd, h, sizeof(h)) || !sendAll(fd, data, len)) return false;
  if (gOutstanding++ == 0) gFirstSeq = seq;
  return true;
}

void flushBatch(int fd) {
  if (gBatchLen == 0) return;
  if (!gBatchFailed && !sendWriteRequest(fd, gBatchPos, gBatch, gBatchLen)) {
    gBatchFailed = true;
    dropClient("send failed");
  }
  gWriteBatches++;
  gBatchLen = 0;
}

// Reads the replies of all outstanding write requests; false if any failed.
bool collectWriteReplies(int fd) {
  bool ok = !gBatchFailed;
  while (gOutstanding > 0 && fd >= 0 && gClient == fd) {
    uint8_t a[12];
    if (!recvAll(fd, a, sizeof(a))) {
      dropClient("no reply");
      ok = false;
      break;
    }
    if (a[0] != 'w' || get32(a + 4) != gFirstSeq) {
      dropClient("protocol error");
      ok = false;
      break;
    }
    if (a[1] != 0) ok = false;  // the PC could not write this part
    gFirstSeq++;
    gOutstanding--;
  }
  if (gOutstanding > 0) ok = false;
  gOutstanding = 0;
  gBatchFailed = false;
  return ok;
}

void resetWorkerState() {
  gBatchLen = 0;
  gOutstanding = 0;
  gBatchFailed = false;
}

// One 'W' chunk in batch mode: returns bytes done or -1.
int32_t batchWrite(const Req &r) {
  int fd = gClient;
  if (fd < 0) return -1;
  uint64_t pos = (uint64_t)r.lba * kBlockSize + r.offset;
  if (gBatchLen > 0 && (pos != gBatchPos + gBatchLen || gBatchLen + r.len > kSegBytes)) flushBatch(fd);
  if (r.len > kSegBytes) return -1;
  if (gBatchLen == 0) gBatchPos = pos;
  memcpy(gBatch + gBatchLen, r.buf, r.len);
  gBatchLen += r.len;
  if (gBatchLen == kSegBytes) flushBatch(fd);
  if (!r.last) return gBatchFailed ? -1 : (int32_t)r.len;
  flushBatch(fd);
  return collectWriteReplies(fd) ? (int32_t)r.len : -1;  // the host's command status waits for the PC
}

// Reads [pos, pos+len) from the PC into dst; false on any failure.
bool pcRead(int fd, uint64_t pos, uint8_t *dst, uint32_t len) {
  uint8_t h[20] = {0};
  h[0] = 'R';
  uint32_t seq = ++gSeq;
  put32(h + 4, seq);
  put32(h + 8, (uint32_t)(pos / kBlockSize));
  put32(h + 12, (uint32_t)(pos % kBlockSize));
  put32(h + 16, len);
  if (!sendAll(fd, h, sizeof(h))) {
    dropClient("send failed");
    return false;
  }
  uint8_t a[12];
  if (!recvAll(fd, a, sizeof(a))) {
    dropClient("no reply");
    return false;
  }
  if (get32(a + 4) != seq || a[0] != 'r') {
    dropClient("protocol error");
    return false;
  }
  if (a[1] != 0) return false;
  if (get32(a + 8) != len || !recvAll(fd, dst, len)) {
    dropClient("short read");
    return false;
  }
  return true;
}

// Brings segment s into the cache (no-op if it is there). False if the PC read failed.
bool fetchSegment(int fd, int32_t s) {
  if (cached(s)) return true;
  uint64_t pos = (uint64_t)s * kSegBytes;
  uint64_t cap = capacityBytes();
  if (pos >= cap) return false;
  uint32_t len = cap - pos < kSegBytes ? (uint32_t)(cap - pos) : kSegBytes;
  // victim: an empty or the least recently used segment
  xSemaphoreTake(gCacheLock, portMAX_DELAY);
  Seg *v = &gSeg[0];
  for (int i = 0; i < gSegCount; i++) {
    if (gSeg[i].idx < 0) {
      v = &gSeg[i];
      break;
    }
    if (gSeg[i].used < v->used) v = &gSeg[i];
  }
  v->idx = -1;  // not readable while it is being filled
  uint32_t gen = gCacheGen;
  xSemaphoreGive(gCacheLock);
  if (!pcRead(fd, pos, v->data, len)) return false;
  xSemaphoreTake(gCacheLock, portMAX_DELAY);
  if (gCacheGen == gen) {  // no write touched the drive meanwhile
    v->idx = s;
    v->len = len;
    v->used = ++gUseClock;
  }
  xSemaphoreGive(gCacheLock);
  return true;
}

// A read the cache could not serve: fetch the segments it covers, then copy.
int32_t cachedRead(const Req &r) {
  int fd = gClient;
  if (fd < 0) return -1;
  uint64_t pos = (uint64_t)r.lba * kBlockSize + r.offset;
  for (int attempt = 0; attempt < 3; attempt++) {
    int32_t first = (int32_t)(pos / kSegBytes), last = (int32_t)((pos + r.len - 1) / kSegBytes);
    for (int32_t s = first; s <= last; s++)
      if (!fetchSegment(fd, s)) return -1;
    if (cacheCopy(pos, r.buf, r.len)) {
      maybePrefetch(pos + r.len - 1);
      return (int32_t)r.len;
    }
    // a write invalidated it in between, or the cache is smaller than the request: retry
  }
  return -1;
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
    // One queue for host requests and prefetches. The host has at most one request waiting
    // (bulk-only transport: the next one comes after this one completes) and at most one
    // prefetch is queued, so a prefetch delays a host request by one fetch at most.
    if (xQueueReceive(gReqQ, &r, portMAX_DELAY) != pdTRUE) continue;
    if (r.type == 'P') {
      xSemaphoreTake(gIoLock, portMAX_DELAY);
      if (gWorkerReset.exchange(false)) resetWorkerState();
      int fd = gClient;
      if (fd >= 0 && gOutstanding == 0 && gBatchLen == 0) {
        int32_t s = (int32_t)((uint64_t)r.lba * kBlockSize / kSegBytes);
        if (!cached(s)) {
          gPrefetches++;
          fetchSegment(fd, s);
        }
      }
      gPrefetchAsked = -1;
      xSemaphoreGive(gIoLock);
      continue;  // no host completion for a prefetch
    }
    xSemaphoreTake(gIoLock, portMAX_DELAY);
    if (gWorkerReset.exchange(false)) resetWorkerState();
    int32_t n;
    if (r.type == 'W' && MSC_WRITE_BATCH && gBatch) {
      n = batchWrite(r);
    } else {
      // any other request after a batch: its replies come first on the socket
      if (gOutstanding > 0 || gBatchLen > 0) {
        int fd = gClient;
        flushBatch(fd);
        collectWriteReplies(fd);
      }
      if (r.type == 'R' && gSegCount > 0) {
        gCacheMisses++;
        n = cachedRead(r);
      } else {
        n = doIo(r);
      }
    }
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
  s += ",\"msc_cache_segments\":" + String(gSegCount);
  s += ",\"msc_cache_hits\":" + String(gCacheHits.load());
  s += ",\"msc_cache_misses\":" + String(gCacheMisses.load());
  s += ",\"msc_prefetches\":" + String(gPrefetches.load());
  s += ",\"msc_write_batches\":" + String(gWriteBatches.load());
  return s;
}

}  // namespace

// SYNCHRONIZE CACHE: every write completes only after the PC has written it, so report
// success instead of the core's "invalid command" (hosts send it after writing).
// The MSC driver's transfer callback (wrapped at link time): when a command block (CBW)
// arrives, note the data length of WRITE commands so onWrite knows which chunk is the last.
extern "C" bool __real_mscd_xfer_cb(uint8_t rhport, uint8_t ep_addr, xfer_result_t event, uint32_t xferred_bytes);
extern "C" bool __wrap_mscd_xfer_cb(uint8_t rhport, uint8_t ep_addr, xfer_result_t event, uint32_t xferred_bytes) {
  if (!(ep_addr & 0x80) && xferred_bytes == 31 && event == XFER_RESULT_SUCCESS) {
    const uint8_t *cbw = usb_last_out_buffer(ep_addr);
    if (cbw && cbw[0] == 'U' && cbw[1] == 'S' && cbw[2] == 'B' && cbw[3] == 'C') {
      uint8_t op = cbw[15];
      uint32_t total = cbw[8] | (cbw[9] << 8) | (cbw[10] << 16) | ((uint32_t)cbw[11] << 24);
      bool write = op == 0x2A || op == 0xAA || op == 0x8A;  // WRITE (10) / (12) / (16)
      gCmdWriteTotal = write ? total : 0;
      gCmdWriteDone = 0;
    }
  }
  return __real_mscd_xfer_cb(rhport, ep_addr, event, xferred_bytes);
}

extern "C" int32_t __real_tud_msc_scsi_cb(uint8_t lun, uint8_t const scsi_cmd[16], void *buffer, uint16_t bufsize);
extern "C" int32_t __wrap_tud_msc_scsi_cb(uint8_t lun, uint8_t const scsi_cmd[16], void *buffer, uint16_t bufsize) {
  if (scsi_cmd[0] == 0x35 || scsi_cmd[0] == 0x91) return 0;  // SYNCHRONIZE CACHE (10) / (16)
  return __real_tud_msc_scsi_cb(lun, scsi_cmd, buffer, bufsize);
}

namespace StoragePipe {

void begin() {
  gReqQ = xQueueCreate(4, sizeof(Req));
  gIoLock = xSemaphoreCreateMutex();
  gCacheLock = xSemaphoreCreateMutex();
  for (int i = 0; i < kSegs; i++) {
    gSeg[i].data = (uint8_t *)heap_caps_malloc(kSegBytes, MALLOC_CAP_SPIRAM | MALLOC_CAP_8BIT);
    if (!gSeg[i].data) break;
    gSegCount++;
  }
  if (MSC_WRITE_BATCH) gBatch = (uint8_t *)heap_caps_malloc(kSegBytes, MALLOC_CAP_SPIRAM | MALLOC_CAP_8BIT);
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
  Log::printf("[MSC] session drive ready: %u blocks x %u B, TCP port %d, read cache %d x %u KB, write batch %s",
              (unsigned)MSC_BLOCK_COUNT, (unsigned)kBlockSize, MSC_TCP_PORT, gSegCount, (unsigned)(kSegBytes / 1024),
              gBatch ? "on" : "off");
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
