# DCS-FM1 firmware (fm1-base app)

Status: **builds a device package (`.fwsc`) and runs in fm1-base's host simulator; not yet run on a real FM-1.** What has been verified, and what has not:

| Check | State |
| --- | --- |
| Protocol codec (`dcs_proto.c`) byte-identical to Python (`dcsfm1/protocol.py`) | verified (`test/test_proto.c`, MSVC, 6 golden vectors incl. 512-byte payload) |
| App logic (`app.c`): HELLO/caps handshake, input ids, events + sequence numbers, long press, pot hysteresis, event queue overflow, display parsing, link states | verified on a host with a **stubbed platform** (`test/test_app.c`) and cross-checked against the Python Mapper (`tests/test_firmware_logic.py`) |
| `app.c` builds against the real fm1-base platform in its **host simulator** (real `plat.h`/`gfx.c`, `-Wall -Wextra` clean) and runs there: handshake, events, display rendering, link loss dims values, PING | verified (`tests/test_firmware_sim.py`, screenshots checked by eye) |
| Device build (JieLi pi32v2 toolchain 20260730.1 in Docker): `dcsfm1.bin` 78,592 B of 581 KB, RAM `.data+.bss` 14,884 B of 96 KB, pool 69,124 B of 336 KB, build.py's own checks (RAM-code calls, 64-bit multiply, soft-double, register access) all ok; package `dcsfm1.fwsc` 614,938 B, identity `FM-1_7700` | verified (build output) |
| Runs on an FM-1 (display, input scan, USB-MIDI SysEx) | **not verified**; flashing is forbidden until backup + restore are verified per device (spec 3.2) |

## Input ids (shared with `dcsfm1/device.py`)

buttons `1..14` (= `B_*` + 1), encoders `20..26` (= `EN_*` + 20), MASTER `30`, keys `32..58`.

## Host simulator build on this PC (what was actually done)

No gcc here. Used: `pip install ziglang pillow`; a 40-line launcher `C:\AI\fm1-firmware\tools\cc.exe` that runs
`zig cc -target x86_64-windows-gnu`; `CC=...cc.exe python tools/build.py dcs_fm1 --host`. One local edit in the
cloned fm1-base: `tools/gen_font.py` skips the `tnum` font feature when Pillow has no libraqm (digit widths differ
slightly from a real build; irrelevant to the logic).

## Build (fm1-base)

fm1-base cloned at `C:\AI\fm1-firmware\fm1-base` (commit `b0976f2`), felucca-bsp `e79a1f8`.

```
copy firmware\dcs_fm1  ->  fm1-base\dcs_fm1
python tools/build.py dcs_fm1 --host     # host simulator (needs a C compiler named cc)
python tools/build.py dcs_fm1            # .fwsc (JieLi toolchain 2.5.3 + AC79 SDK)
```

## Host tests

```
python firmware/dcs_fm1/test/gen_golden.py
firmware/dcs_fm1/test/build_test.bat        # codec vs Python golden vectors
firmware/dcs_fm1/test/build_app_test.bat    # app logic with stubbed platform
python -m unittest tests.test_firmware_logic
```

## Known limits / TODO

- Only pages `0..7` are drawn (8 rows on the 240x240 screen). Mapper pages >= 8 are ignored.
- No page-switch message yet (spec 9.3 "page change on input").
- `flash_uid` in HELLO is the 16-byte `plat_chip_uid()` folded to 8 bytes (XOR). If the platform returns no UID the
  fold is all zero and the Mapper treats two such devices as an identity conflict (safe, but unusable).
- The device keeps no settings and never writes flash (ADR-003).

## Device (.fwsc) build on this PC (done 2026-11-10)

Environment: Docker Desktop (WSL2 backend; the `WslService` had to be switched from Disabled to Manual by the
user), JieLi Linux toolchain from `tools/get_toolchain.sh` (extracted to `C:\AI\fm1-firmware\jieli`; its
`libcompiler-rt.a` symlinks could not be created on NTFS, the build did not need them), `git submodule update
--init` for `bsp` (felucca-bsp, the commit fm1-base pins).

SDK files: `uboot.boot`, `cfg_tool.bin`, `cfg/eq_cfg_hw.bin` taken from the third-party mirror
`amitv87/fw-AC79_AIoT_SDK` (no official public repository was found) and **accepted only because their SHA-256
equal the hashes pinned in fm1-base `tools/build.py`** (SDK V1.2.1). They sit in `C:\AI\fm1-firmware\ac79_sdk`.

```
set PYTHONUTF8=1
set JIELI_TOOLCHAIN=C:\AI\fm1-firmware\jieli\jieli-linux-toolchains-20260730.1
set AC79_SDK=C:\AI\fm1-firmware\ac79_sdk
python tools/build.py dcs_fm1          # -> dcs_fm1/build/dcsfm1.fwsc
```

Local edits to the fm1-base checkout (not upstreamed; `fm1-base-windows.patch` in this directory): `tools/build.py`
passes `/work`-relative POSIX paths to the Linux container when the host is Windows; `tools/gen_font.py` skips the
`tnum` font feature when Pillow has no libraqm. Findings from the first device build: the device build has no
`<string.h>` (felucca-bsp `chip/libc.c` provides `memset/memcpy/memcmp`; `app.c` declares them itself), and USB audio
is on by default (`fm1.toml` now sets `usb_audio_in/out = false`).

The `.fwsc` contains JieLi SDK blobs: it is **not** committed to this repository (fm1-base LICENSING.md). Release packages carry it, with the
licence texts and source commits (`mapper-cs/release.ps1`; the SDK files are Apache-2.0).

**Real hardware (2026-12-13):** installed with M-Flasher on an FM-1 with m-bootloader after two identical full
backups. USB MIDI handshake works, all 49 inputs report (14 buttons, 7 encoders, MASTER 0..127, 27 keys). The unit
ID was zero in the first build (fm1-base reads the flash UID only with Wi-Fi/BLE; patched in
`fm1-base-windows.patch`) and is non-zero now. Screen appearance, encoder positions/direction with the Mapper, and
DCS-BIOS end to end are not yet verified.
