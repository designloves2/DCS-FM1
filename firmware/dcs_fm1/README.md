# DCS-FM1 firmware (fm1-base app)

Status: **runs in fm1-base's host simulator; not yet built for or run on a real FM-1.** What has been verified, and what has not:

| Check | State |
| --- | --- |
| Protocol codec (`dcs_proto.c`) byte-identical to Python (`dcsfm1/protocol.py`) | verified (`test/test_proto.c`, MSVC, 6 golden vectors incl. 512-byte payload) |
| App logic (`app.c`): HELLO/caps handshake, input ids, events + sequence numbers, long press, pot hysteresis, event queue overflow, display parsing, link states | verified on a host with a **stubbed platform** (`test/test_app.c`) and cross-checked against the Python Mapper (`tests/test_firmware_logic.py`) |
| `app.c` builds against the real fm1-base platform in its **host simulator** (real `plat.h`/`gfx.c`, `-Wall -Wextra` clean) and runs there: handshake, events, display rendering, link loss dims values, PING | verified (`tests/test_firmware_sim.py`, screenshots checked by eye) |
| JieLi toolchain build (`.fwsc`), size budget (581 KB / 96 KB) | **not verified** |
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

## Device (.fwsc) build: blocked on this PC

fm1-base's `tools/build.py` runs the JieLi pi32v2 toolchain, which is **Linux x86-64 only** (`JIELI_TOOLCHAIN`;
on Windows/macOS every tool runs in a linux/amd64 container via Docker). Checked 2026-11-10: WSL is not running
(`wsl --status` -> 0x80070422), Docker is not installed. The build also reads three files from a JieLi AC79 SDK
checkout (`uboot.boot`, `cfg_tool.bin`, `eq_cfg_hw.bin`; `$AC79_SDK`). Not downloaded: nothing could run it here.
Options: enable WSL2 or install Docker (system changes, user's call), use a Linux machine, or build in CI.
