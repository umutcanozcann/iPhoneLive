#pragma once
// USB mass storage whose blocks live on the PC: the USB host (e.g. an iPhone) sees a USB
// drive; every READ10/WRITE10 is forwarded over an authenticated TCP channel to the PC app,
// which keeps a disk image in its session folder and extracts the files written to it.
// The medium is reported present only while the PC end is connected.
//
// TCP port MSC_TCP_PORT, one client. Text handshake, then binary:
//   PC -> board  "AUTH <password>\n"      board -> PC  "OK <block_count> <block_size>\n"
//   board -> PC  request:  type 'R'|'W' (1), 0 (3), seq (u32), lba (u32), offset (u32), len (u32)
//                          [+ len bytes of data for 'W']
//   PC -> board  reply:    type 'r'|'w' (1), status (1, 0 = ok), 0 (2), seq (u32), len (u32)
//                          [+ len bytes of data for 'r']
//   (all integers little endian; byte position = lba * block_size + offset)
#include <Arduino.h>

namespace StoragePipe {
void begin();   // call before USB.begin(): registers the MSC interface
void loop();
}
