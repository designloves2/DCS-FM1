# ESP32-S3 portable switcher: design notes (to resume after the FM-1 arrives)

## Decided
- Board: ESP32-S3 (QFN56 rev0.2, 16 MB flash, 8 MB PSRAM). Native USB port (GPIO19/20) is the one that talks to the FM-1; the UART port can power the board.
- Switch actions: **To DCS** (backup current first), **Restore backup** (this unit's newest), **To stock** (M-VAVE image).
- Safety rules: see README.md (implemented and tested in `core/`, 14/14 also pass on the board).

## UI: two buttons + one RGB LED (no screen)
| Part | Pin | Wiring |
|---|---|---|
| Button A (select) | GPIO4 | other side to GND, internal pull-up |
| Button B (run) | GPIO5 | other side to GND, internal pull-up |
| External LED (WS2812 type) | GPIO6 | DIN to GPIO6, 5V to 5V pin, GND to GND |
Do not use GPIO0 (BOOT button, needed for re-flashing the ESP32), GPIO19/20 (USB), GPIO3/45/46 (strapping), GPIO35-37 (PSRAM).

- A short press: next action (skip actions that are not possible, e.g. restore with no backup). A long press (1 s): cancel.
- B long press (1 s): run the selected action. A short press does nothing (no accidental writes).
- Colours: white slow blink = waiting for FM-1; blue = To DCS; yellow = Restore backup; purple = To stock; orange fast blink = working; green = done; red = failed (blink count = reason: 1 backup, 2 image missing, 3 write verify, 4 USB).
- An external LED is preferred for the 3D-printed case (any 5 mm hole); the board LED can serve for bench tests (check whether it is GPIO48 or GPIO38 on this board revision).

## Case notes
Keep BOOT/RST and both USB ports reachable. The ESP32 must give the FM-1 5 V when acting as USB host: check on the real unit whether the FM-1 has its own power, and whether this board can route 5 V to the native port (USB-OTG jumper / external 5 V).

## To do when the FM-1 is here (in this order)
1. Check how the FM-1 enters download mode over USB and which USB device it shows (VID/PID).
2. Check whether the ESP32-S3 USB host can speak the JieLi bulk protocol M-Flasher uses (read the M-Flasher source in `C:\AI\fm1-firmware`).
3. Write `main/`: USB host + JieLi read/write, firmware storage on the 16 MB flash, buttons + LED states above.
4. Optional: a menu on the FM-1 LCD, only when the DCS firmware is installed (SysEx), and a Wi-Fi status page for a phone.
5. Never write to a real FM-1 before its backup is stored and read back identical (spec 3.2).

## Local-only
`board_backup/` holds a full 16 MB backup of the ESP32-S3 as it was before the first self-test was flashed (not committed).
