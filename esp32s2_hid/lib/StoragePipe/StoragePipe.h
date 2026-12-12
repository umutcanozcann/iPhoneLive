#pragma once
// USB mass storage whose blocks live on the PC: the USB host (e.g. an iPhone) sees a USB
// drive; every READ10/WRITE10 is forwarded over an authenticated TCP channel to the PC app,
// which keeps a disk image (%USERPROFILE%\iPhoneLive\usb_drive) and extracts the files
// written to it into the current session folder.
// The medium is reported present only while the PC end is connected.
//
// TCP port MSC_TCP_PORT, one client. Text handshake, then binary:
//   PC -> board  "AUTH <password> [<volume id hex> [<blocks decimal>]]\n"  (blocks: drive size the
//                PC's image has; the board reports it to the USB host)
//                                         board -> PC  "OK <block_count> <block_size>\n"
//   A different volume id than the one the host saw earlier in this boot makes the board
//   re-enumerate USB (the host would otherwise keep using its cached FAT of the old image).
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
