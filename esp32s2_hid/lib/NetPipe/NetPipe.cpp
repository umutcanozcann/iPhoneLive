#include "NetPipe.h"

#include <WiFi.h>
#include <esp_mac.h>
#include <lwip/sockets.h>
#include <esp_timer.h>

#include <atomic>

#include "Log.h"
#include "OtaService.h"
#include "config.h"
#include "esp32-hal-tinyusb.h"
#include "tusb.h"
#include "device/usbd_pvt.h"
#include "device/dcd.h"

#ifndef NET_UDP_PORT
#define NET_UDP_PORT 5556
#endif
#ifndef NET_PEER_TIMEOUT_MS
#define NET_PEER_TIMEOUT_MS 30000
#endif

namespace {

constexpr uint16_t kMtu = CFG_TUD_NET_MTU;  // 1514: Ethernet header + 1500 payload

char gMacStr[13];  // MAC the USB host uses for its side of the link (iMACAddress)
int gSock = -1;

// tunnel peer (set by the UDP task, read by the USB task)
portMUX_TYPE gPeerMux = portMUX_INITIALIZER_UNLOCKED;
sockaddr_in gPeer = {};
std::atomic<bool> gHasPeer{false};
std::atomic<uint32_t> gPeerSeen{0};

// counters
std::atomic<uint32_t> gUsbRxFrames{0}, gUsbRxBytes{0}, gUsbRxDropped{0};
std::atomic<uint32_t> gUsbTxFrames{0}, gUsbTxBytes{0}, gUsbTxDropped{0};
std::atomic<uint32_t> gUdpRejected{0};
std::atomic<bool> gNetUp{false};      // first frame received from the USB host
bool gNetUpLogged = false;
uint8_t gNcmEpIn = 0;  // NCM bulk IN endpoint address, set when the descriptor is built
uint8_t gRhport = 0;    // USB port the NCM IN endpoint lives on (set on its first transfer)
bool gPeerLogged = false;

// USB -> UDP staging buffer (USB task only)
uint8_t gUpBuf[1 + kMtu];

// UDP -> USB single transmit slot (UDP task fills, USB task sends)
struct TxSlot {
  uint8_t buf[kMtu];
  uint16_t len;
  std::atomic<uint32_t> gen{0};
  std::atomic<bool> sent{false};
} gTx;
SemaphoreHandle_t gTxTry = nullptr;

uint16_t loadDescriptor(uint8_t *dst, uint8_t *itf) {
  uint8_t strIdx = tinyusb_add_string_descriptor("S2HID Ethernet");
  uint8_t macIdx = tinyusb_add_string_descriptor(gMacStr);
  uint8_t epNotif = tinyusb_get_free_in_endpoint();
  uint8_t epIn = tinyusb_get_free_in_endpoint();
  uint8_t epOut = tinyusb_get_free_out_endpoint();
  Log::printf("[NET] NCM endpoints: notif 0x%02X, in 0x%02X, out 0x%02X", 0x80 | epNotif, 0x80 | epIn, epOut);
  if (!epNotif || !epIn || !epOut) Log::printf("[NET] ERROR: not enough free USB endpoints");
  // Bulk packet size follows the port: 64 on full speed (S2), 512 on the P4's high-speed port
  // (a 64-byte bulk endpoint is invalid at high speed).
  gNcmEpIn = (uint8_t)(0x80 | epIn);
  // Notification interval: at full speed bInterval is in ms (50 = 50 ms); at high speed it is an
  // exponent, 2^(n-1) x 125 us, and must be 1..16. 50 was invalid on the P4's high-speed port;
  // 9 = 32 ms. Suspect (17.12.2026) for the iPhone resetting the bus when it rebuilds the network
  // interface (Wi-Fi off, phone call): it may wait for a connection notice it never polls for.
  const uint8_t notifInterval = CFG_TUD_ENDPOINT_SIZE > 64 ? 9 : 50;
  uint8_t desc[] = {TUD_CDC_NCM_DESCRIPTOR(*itf, strIdx, macIdx, (uint8_t)(0x80 | epNotif), 64, epOut,
                                           (uint8_t)(0x80 | epIn), CFG_TUD_ENDPOINT_SIZE, kMtu, notifInterval, 0)};
  *itf += 2;
  memcpy(dst, desc, sizeof(desc));
  return sizeof(desc);
}

void renewFn(void *) { tud_network_recv_renew(); }

// 1 = hand TinyUSB a frame only while no IN transfer is in flight, so every NTB carries one
// datagram. Tested 17.12.2026 (1.4.6): the iPhone's clear-halt bursts happened all the same, at
// almost no traffic, so packing is not their cause. Off by default.
#ifndef NCM_ONE_DATAGRAM
#define NCM_ONE_DATAGRAM 0
#endif
std::atomic<uint32_t> gInWaitBusy{0};  // tries that waited because an IN transfer was in flight

void tryXmitFn(void *param) {
  uint32_t gen = (uint32_t)(uintptr_t)param;
  bool idle = !NCM_ONE_DATAGRAM || !gNcmEpIn || !usbd_edpt_busy(gRhport, gNcmEpIn);
  if (!idle) gInWaitBusy++;
  if (idle && gen == gTx.gen && !gTx.sent && tud_network_can_xmit(gTx.len)) {
    tud_network_xmit(gTx.buf, gTx.len);
    gTx.sent = true;
  }
  xSemaphoreGive(gTxTry);
}

// Frames to the USB host that could not be handed over quickly (the host was not taking them).
std::atomic<uint32_t> gUsbTxSlow{0}, gUsbTxMaxMs{0}, gUpSendMaxUs{0};
uint32_t gStallStart = 0;   // millis() when frames to the host started to be dropped (0 = none)
uint32_t gStallDrops = 0;

// UDP task: hand one frame to the USB task; give up after kTxBudgetMs and drop it.
// It used to wait up to 50 x 500 ms per frame when the host stopped taking frames: the UDP
// task then stopped reading its socket, received datagrams piled up in the Wi-Fi receive
// buffers, and the board went deaf on Wi-Fi (HID TCP and the tunnel hellos stalled too).
constexpr uint32_t kTxBudgetMs = 20;
void snapshot(char why);  // below, next to the trace queue
void xmitToUsb(const uint8_t *frame, uint16_t len) {
  if (!tud_mounted()) {
    gUsbTxDropped++;
    return;
  }
  uint32_t t0 = millis();
  memcpy(gTx.buf, frame, len);
  gTx.len = len;
  gTx.sent = false;
  uint32_t gen = ++gTx.gen;  // a late try for an older frame will not send this one
  // Keep at most one try queued in the USB task: a full usbd event queue would block the
  // USB task on its own queue (usbd_defer_func waits forever when not called from an ISR).
  xSemaphoreTake(gTxTry, 0);  // clear a stale give
  while (!gTx.sent && millis() - t0 < kTxBudgetMs) {
    usbd_defer_func(tryXmitFn, (void *)(uintptr_t)gen, false);
    if (xSemaphoreTake(gTxTry, pdMS_TO_TICKS(kTxBudgetMs)) != pdTRUE) break;  // USB task busy/stuck
    if (!gTx.sent) vTaskDelay(1);
  }
  uint32_t took = millis() - t0;
  if (took > gUsbTxMaxMs) gUsbTxMaxMs = took;
  if (gTx.sent) {
    gUsbTxFrames++;
    gUsbTxBytes += len;
    if (gStallStart) {
      Log::printf("[NET] host takes frames again after %lu ms (%lu frames dropped)",
                  (unsigned long)(millis() - gStallStart), (unsigned long)gStallDrops);
      gStallStart = 0;
    }
  } else {
    gUsbTxDropped++;
    gUsbTxSlow++;
    if (!gStallStart) {
      gStallStart = t0 ? t0 : 1;
      gStallDrops = 0;
      Log::printf("[NET] host not taking frames: dropping (waited %lu ms)", (unsigned long)took);
      snapshot('T');
    }
    gStallDrops++;
  }
}

bool samePeer(const sockaddr_in &a) {
  portENTER_CRITICAL(&gPeerMux);
  bool same = a.sin_addr.s_addr == gPeer.sin_addr.s_addr && a.sin_port == gPeer.sin_port;
  portEXIT_CRITICAL(&gPeerMux);
  return same;
}

void udpTask(void *) {
  static uint8_t buf[1 + kMtu + 64];
  const size_t pwLen = strlen(OTA_PASSWORD);
  for (;;) {
    sockaddr_in from = {};
    socklen_t fromLen = sizeof(from);
    int n = recvfrom(gSock, buf, sizeof(buf), 0, (sockaddr *)&from, &fromLen);
    if (n <= 0) {
      vTaskDelay(pdMS_TO_TICKS(10));
      continue;
    }
    uint8_t type = buf[0];
    if (type == 'H') {
      if ((size_t)(n - 1) == pwLen && memcmp(buf + 1, OTA_PASSWORD, pwLen) == 0) {
        bool changed = !gHasPeer || !samePeer(from);
        portENTER_CRITICAL(&gPeerMux);
        gPeer = from;
        portEXIT_CRITICAL(&gPeerMux);
        gPeerSeen = millis();
        gHasPeer = true;
        if (changed) gPeerLogged = false;  // log new peers only, not every keepalive hello
        const uint8_t ack = 'A';
        sendto(gSock, &ack, 1, 0, (sockaddr *)&from, sizeof(from));
      } else {
        gUdpRejected++;
      }
      continue;
    }
    if (!gHasPeer || !samePeer(from)) {
      gUdpRejected++;
      continue;
    }
    gPeerSeen = millis();
    if (type == 'F' && n - 1 >= 14 && n - 1 <= kMtu) xmitToUsb(buf + 1, n - 1);
  }
}

// ---- NCM trace: the TinyUSB NCM driver is a prebuilt library, so its entry points are
// wrapped at link time (-Wl,--wrap=..., see platformio.ini) to see what the host does.
struct TraceEv {
  char kind;  // C control, O open, R reset, X transfer complete, F packet filter
  uint8_t a, b, c;
  uint16_t v, i, l;
  uint32_t n;
  uint8_t dlen;
  uint8_t data[16];
};
QueueHandle_t gTraceQ = nullptr;
std::atomic<uint32_t> gTrCtrl{0}, gTrCtrlFail{0}, gTrOutXfers{0}, gTrOutBytes{0}, gTrInXfers{0}, gTrInBytes{0};
// NCM bulk IN diagnostics (P4 high speed, 17.12.2026: the phone cleared the IN endpoint halt and
// reset the bus): transfers started whose length is a whole number of packets (the host then
// needs a zero-length packet to end the transfer), zero-length packets started, failed transfers.
std::atomic<uint32_t> gInFullPkt{0}, gInZlp{0}, gInFail{0};
std::atomic<uint32_t> gInMulti{0};  // NTBs sent with more than one datagram
std::atomic<uint32_t> gToggleResets{0};  // CLEAR_FEATURE(ENDPOINT_HALT) on a running NCM endpoint
// IN endpoint snapshot, taken on the first clear-halt of a burst and when the host stops taking
// frames: does the board still have a transfer armed, do completions continue, what was sent last.
std::atomic<uint32_t> gInStarts{0};
volatile uint16_t gLastInLen = 0;
uint8_t gLastInHdr[12] = {};
uint32_t gLastHaltMs = 0;
uint8_t *volatile gLastOutBuf[16] = {};
uint32_t gTrXferLogged = 0;

void trace(const TraceEv &e) {
  if (gTraceQ) xQueueSend(gTraceQ, &e, 0);
}

// why: H first clear-halt of a burst, T host stopped taking frames, O interface opened
void snapshot(char why) {
  TraceEv e = {'S', (uint8_t)why, (uint8_t)tud_speed_get(), (uint8_t)(gNcmEpIn && usbd_edpt_busy(gRhport, gNcmEpIn)),
               (uint16_t)gInStarts.load(), (uint16_t)gTrInXfers.load(), gLastInLen, millis(), 12, {0}};
  memcpy(e.data, gLastInHdr, 12);
  trace(e);
}

void drainTrace() {
  TraceEv e;
  while (gTraceQ && xQueueReceive(gTraceQ, &e, 0) == pdTRUE) {
    switch (e.kind) {
      case 'C':
        Log::printf("[NCM] ctrl stage %u type 0x%02X req 0x%02X val 0x%04X idx %u len %u -> %s", e.a, e.b, e.c, e.v,
                    e.i, e.l, e.n ? "ok" : "STALL");
        break;
      case 'S': {
        char hex[3 * 12 + 1];
        for (int k = 0; k < 12; k++) sprintf(hex + 3 * k, "%02X ", e.data[k]);
        hex[3 * 12] = 0;
        Log::printf("[NCM] snap %c speed %s in_busy %u in_started %u in_done %u last_len %u hdr %s", e.a,
                    e.b == TUSB_SPEED_HIGH ? "high" : (e.b == TUSB_SPEED_FULL ? "full" : "other"), e.c, e.v, e.i, e.l, hex);
        break;
      }
      case 'O':
        Log::printf("[NCM] open itf %u alt %u class 0x%02X -> %u bytes", e.a, e.b, e.c, (unsigned)e.n);
        break;
      case 'R':
        Log::printf("[NCM] reset");
        break;
      case 'F':
        Log::printf("[NCM] packet filter 0x%04X", e.v);
        break;
      case 'X': {
        if (gTrXferLogged++ >= 40) break;  // keep the log readable; counters keep counting
        char hex[3 * 16 + 1] = {0};
        for (int k = 0; k < e.dlen; k++) snprintf(hex + 3 * k, 4, "%02X ", e.data[k]);
        Log::printf("[NCM] xfer ep 0x%02X result %u bytes %u %s", e.a, e.b, (unsigned)e.n, hex);
        break;
      }
    }
  }
}

String infoFields() {
  String s;
  s += "\"ncm_ctrl\":" + String(gTrCtrl.load());
  s += ",\"ncm_ctrl_stall\":" + String(gTrCtrlFail.load());
  s += ",\"ncm_out_xfers\":" + String(gTrOutXfers.load());
  s += ",\"ncm_out_bytes\":" + String(gTrOutBytes.load());
  s += ",\"ncm_in_xfers\":" + String(gTrInXfers.load());
  s += ",\"ncm_in_bytes\":" + String(gTrInBytes.load());
  s += ",\"ncm_in_full_pkt\":" + String(gInFullPkt.load());
  s += ",\"ncm_in_zlp\":" + String(gInZlp.load());
  s += ",\"ncm_in_fail\":" + String(gInFail.load());
  s += ",\"ncm_toggle_resets\":" + String(gToggleResets.load());
  s += ",\"ncm_one_datagram\":" + String(NCM_ONE_DATAGRAM ? "true" : "false");
  s += ",\"ncm_in_multi\":" + String(gInMulti.load());
  s += ",\"ncm_in_wait_busy\":" + String(gInWaitBusy.load());
  s += ",\"usb_speed\":\"" + String(tud_speed_get() == TUSB_SPEED_HIGH ? "high" : "full") + "\"";
  s += ",\"ncm_in_started\":" + String(gInStarts.load());
  s += ",\"net_up\":" + String(gNetUp ? "true" : "false");
  s += ",\"net_peer\":" + String(gHasPeer ? "true" : "false");
  s += ",\"net_usb_rx_frames\":" + String(gUsbRxFrames.load());
  s += ",\"net_usb_rx_bytes\":" + String(gUsbRxBytes.load());
  s += ",\"net_usb_rx_dropped\":" + String(gUsbRxDropped.load());
  s += ",\"net_usb_tx_frames\":" + String(gUsbTxFrames.load());
  s += ",\"net_usb_tx_bytes\":" + String(gUsbTxBytes.load());
  s += ",\"net_usb_tx_dropped\":" + String(gUsbTxDropped.load());
  s += ",\"net_usb_tx_slow\":" + String(gUsbTxSlow.load());
  s += ",\"net_usb_tx_max_ms\":" + String(gUsbTxMaxMs.load());
  s += ",\"net_up_send_max_us\":" + String(gUpSendMaxUs.load());
  s += ",\"net_udp_rejected\":" + String(gUdpRejected.load());
  s += ",\"net_host_mac\":\"" + String(gMacStr) + "\"";
  return s;
}

}  // namespace

// ---- TinyUSB NCM callbacks (override the weak ones in the Arduino core) ----

extern "C" bool tud_network_recv_cb(const uint8_t *src, uint16_t size) {
  gNetUp = true;
  gUsbRxFrames++;
  gUsbRxBytes += size;
  bool sent = false;
  if (gHasPeer && size <= kMtu) {
    sockaddr_in peer;
    portENTER_CRITICAL(&gPeerMux);
    peer = gPeer;
    portEXIT_CRITICAL(&gPeerMux);
    gUpBuf[0] = 'F';
    memcpy(gUpBuf + 1, src, size);
    int64_t t0 = esp_timer_get_time();
    sent = sendto(gSock, gUpBuf, size + 1, MSG_DONTWAIT, (sockaddr *)&peer, sizeof(peer)) >= 0;
    uint32_t us = (uint32_t)(esp_timer_get_time() - t0);  // runs in the USB task: must stay short
    if (us > gUpSendMaxUs) gUpSendMaxUs = us;
  }
  if (!sent) gUsbRxDropped++;
  // The frame was copied; ask for the next one once this callback has returned.
  usbd_defer_func(renewFn, nullptr, false);
  return true;
}

extern "C" uint16_t tud_network_xmit_cb(uint8_t *dst, void *ref, uint16_t arg) {
  memcpy(dst, ref, arg);
  return arg;
}

// tud_network_init_cb() is only called for ECM/RNDIS, not for NCM, so it is not used.

extern "C" void tud_network_set_packet_filter_cb(uint16_t packet_filter) {
  TraceEv e = {'F', 0, 0, 0, packet_filter, 0, 0, 0, 0, {0}};
  trace(e);
}

// ---- link-time wrappers around the prebuilt NCM driver (trace only) ----
extern "C" {
bool __real_netd_control_xfer_cb(uint8_t rhport, uint8_t stage, tusb_control_request_t const *request);
bool __wrap_netd_control_xfer_cb(uint8_t rhport, uint8_t stage, tusb_control_request_t const *request) {
  bool r = __real_netd_control_xfer_cb(rhport, stage, request);
  // CLEAR_FEATURE(ENDPOINT_HALT) must reset the endpoint's data toggle to DATA0 even when the
  // endpoint is not halted (USB 2.0, 9.4.5); TinyUSB does it only for a halted endpoint. Done here
  // to follow the spec. It did not stop the iPhone's clear-halt bursts on the NCM IN endpoint
  // (17.12.2026, 1.4.4), so it is not their cause. The core forwards this request to the class driver.
  if (stage == CONTROL_STAGE_SETUP && request->bmRequestType == 0x02 && request->bRequest == TUSB_REQ_CLEAR_FEATURE &&
      request->wValue == TUSB_REQ_FEATURE_EDPT_HALT) {
    uint8_t ep = (uint8_t)request->wIndex;
    if (millis() - gLastHaltMs > 1000) snapshot('H');
    gLastHaltMs = millis();
    if (!usbd_edpt_stalled(rhport, ep)) {
      dcd_edpt_clear_stall(rhport, ep);  // DWC2: clears STALL (not set) and sets DATA0
      gToggleResets++;
    }
    r = true;  // a standard request; the core acknowledges it anyway
  }
  if (stage == CONTROL_STAGE_SETUP) gTrCtrl++;
  if (!r) gTrCtrlFail++;
  if (stage == CONTROL_STAGE_SETUP || !r) {
    TraceEv e = {'C', stage, request->bmRequestType, request->bRequest, request->wValue, request->wIndex,
                 request->wLength, r, 0, {0}};
    trace(e);
  }
  return r;
}

uint16_t __real_netd_open(uint8_t rhport, tusb_desc_interface_t const *itf_desc, uint16_t max_len);
uint16_t __wrap_netd_open(uint8_t rhport, tusb_desc_interface_t const *itf_desc, uint16_t max_len) {
  uint16_t n = __real_netd_open(rhport, itf_desc, max_len);
  snapshot('O');
  TraceEv e = {'O', itf_desc->bInterfaceNumber, itf_desc->bAlternateSetting, itf_desc->bInterfaceClass, 0, 0, 0, n, 0, {0}};
  trace(e);
  return n;
}

void __real_netd_reset(uint8_t rhport);
void __wrap_netd_reset(uint8_t rhport) {
  __real_netd_reset(rhport);
  TraceEv e = {'R', 0, 0, 0, 0, 0, 0, 0, 0, {0}};
  trace(e);
}

bool __real_usbd_edpt_xfer(uint8_t rhport, uint8_t ep_addr, uint8_t *buffer, uint16_t total_bytes, bool is_isr);
bool __wrap_usbd_edpt_xfer(uint8_t rhport, uint8_t ep_addr, uint8_t *buffer, uint16_t total_bytes, bool is_isr) {
  if (!(ep_addr & 0x80)) gLastOutBuf[ep_addr & 0x0F] = buffer;  // remember where OUT data lands
  else if (ep_addr == gNcmEpIn) {
    gRhport = rhport;
    gInStarts++;
    gLastInLen = total_bytes;
    if (buffer && total_bytes >= 12) {
      memcpy(gLastInHdr, buffer, 12);
      uint16_t ndp = buffer[10] | (buffer[11] << 8);  // NTH16 wNdpIndex
      if (ndp + 8 <= total_bytes && memcmp(buffer + ndp, "NCM0", 4) == 0) {
        uint16_t ndpLen = buffer[ndp + 4] | (buffer[ndp + 5] << 8);
        // count filled entries: TinyUSB sizes the NDP for the maximum number of datagrams
        int used = 0;
        for (uint32_t e = ndp + 8; e + 4 <= (uint32_t)ndp + ndpLen && e + 4 <= total_bytes; e += 4)
          if (buffer[e] | buffer[e + 1] | buffer[e + 2] | buffer[e + 3]) used++;
        if (used > 1) gInMulti++;
      }
    }
    if (total_bytes == 0) gInZlp++;
    else if (total_bytes % CFG_TUD_ENDPOINT_SIZE == 0) gInFullPkt++;
  }
  return __real_usbd_edpt_xfer(rhport, ep_addr, buffer, total_bytes, is_isr);
}

// Where the last OUT transfer on an endpoint landed (StoragePipe reads the MSC command block).
uint8_t *usb_last_out_buffer(uint8_t ep_addr) { return gLastOutBuf[ep_addr & 0x0F]; }

bool __real_netd_xfer_cb(uint8_t rhport, uint8_t ep_addr, xfer_result_t result, uint32_t xferred_bytes);
bool __wrap_netd_xfer_cb(uint8_t rhport, uint8_t ep_addr, xfer_result_t result, uint32_t xferred_bytes) {
  TraceEv e = {'X', ep_addr, (uint8_t)result, 0, 0, 0, 0, xferred_bytes, 0, {0}};
  if (ep_addr & 0x80) {
    if (ep_addr == gNcmEpIn && result != XFER_RESULT_SUCCESS) gInFail++;
    gTrInXfers++;
    gTrInBytes += xferred_bytes;
  } else {
    gTrOutXfers++;
    gTrOutBytes += xferred_bytes;
    uint8_t *buf = gLastOutBuf[ep_addr & 0x0F];
    if (buf && xferred_bytes) {
      e.dlen = xferred_bytes < 16 ? xferred_bytes : 16;
      memcpy(e.data, buf, e.dlen);  // copy before the driver reuses the buffer
    }
  }
  trace(e);
  return __real_netd_xfer_cb(rhport, ep_addr, result, xferred_bytes);
}
}  // extern "C"

namespace NetPipe {

void begin() {
  uint8_t mac[6] = {0};
  esp_efuse_mac_get_default(mac);  // factory base MAC: also on the P4, which has no Wi-Fi MAC of its own
  // Locally administered address for the host side, derived from the chip MAC.
  snprintf(gMacStr, sizeof(gMacStr), "02%02X%02X%02X%02X%02X", mac[1], mac[2], mac[3], mac[4], mac[5]);

  gTxTry = xSemaphoreCreateBinary();
  gTraceQ = xQueueCreate(64, sizeof(TraceEv));
  gSock = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
  sockaddr_in addr = {};
  addr.sin_family = AF_INET;
  addr.sin_port = htons(NET_UDP_PORT);
  addr.sin_addr.s_addr = htonl(INADDR_ANY);
  if (gSock < 0 || bind(gSock, (sockaddr *)&addr, sizeof(addr)) < 0) {
    Log::printf("[NET] ERROR: UDP socket on port %d failed", NET_UDP_PORT);
  } else {
    xTaskCreate(udpTask, "net_udp", 4096, nullptr, 3, nullptr);
  }
  tinyusb_enable_interface(USB_INTERFACE_CUSTOM, TUD_CDC_NCM_DESC_LEN, loadDescriptor);
  OtaService::addInfo(infoFields);
  Log::printf("[NET] NCM bridge ready, UDP port %d, host MAC %s", NET_UDP_PORT, gMacStr);
}

void loop() {
  drainTrace();
  if (gNetUp && !gNetUpLogged) {
    gNetUpLogged = true;
    Log::printf("[NET] first frame from the USB host");
  }
  if (gHasPeer && !gPeerLogged) {
    gPeerLogged = true;
    char ip[16];
    portENTER_CRITICAL(&gPeerMux);
    uint32_t a = gPeer.sin_addr.s_addr;
    uint16_t p = ntohs(gPeer.sin_port);
    portEXIT_CRITICAL(&gPeerMux);
    inet_ntoa_r(*(in_addr *)&a, ip, sizeof(ip));
    Log::printf("[NET] tunnel peer %s:%u", ip, p);
  }
  // Read the timestamp before millis(): the UDP task may update it in between, and an
  // unsigned 'now - later' would wrap into a huge age.
  uint32_t seen = gPeerSeen;
  if (gHasPeer && (int32_t)(millis() - seen) > NET_PEER_TIMEOUT_MS) {
    gHasPeer = false;
    Log::printf("[NET] tunnel peer timed out");
  }
}

}  // namespace NetPipe
