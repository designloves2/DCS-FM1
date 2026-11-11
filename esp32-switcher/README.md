# ESP32-S3 portable FM-1 firmware switcher (skeleton)

Plug the ESP32-S3 into an FM-1 by USB (no PC) and switch its firmware:

| Action | What happens |
|---|---|
| To DCS | back up what the unit holds now (SLOOP, stock, anything), verify, write DCS firmware, read back |
| Restore backup | write the newest backup of *this unit* (by flash UID), read back |
| To stock | write the M-VAVE stock image, read back |

## Safety rules (implemented and tested in `core/`)
- Nothing is written before the unit's current image is stored and read back identical (CRC32).
- A missing or wrong image is reported before the chip is touched.
- A write that does not read back identical is an error, never "done". The backup stays, so recovery is possible.
- Backups are named per unit: `bk_<flash uid>_<crc>`; a restore never uses another unit's backup.
- If the unit already holds the target image, nothing is written.

## Status
| Part | State |
|---|---|
| `core/` rules (state machine, naming, verify) | done, host tests pass (`test/build_test.bat`) |
| Board: ESP32-S3 QFN56 rev0.2, 16 MB flash, 8 MB PSRAM, native USB on COM4 | checked (read only) |
| `pio/` on-board self-test (virtual FM-1 in PSRAM): flashed to the ESP32-S3, 14/14 checks pass | done (image size 256 KB in the test; board backup kept locally, not committed) |
| `main/` USB host + JieLi download protocol, storage on flash, button/LED UI | **not written: needs a real FM-1** (download-mode entry, USB protocol) |
| ESP-IDF toolchain | not installed (large download, ask first) |

Open points that need the real unit: how the FM-1 enters download mode over USB, and whether the ESP32-S3 USB host can speak the JieLi bulk protocol that M-Flasher uses on the PC.
