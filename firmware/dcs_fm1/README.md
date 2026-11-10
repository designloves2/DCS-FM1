# DCS-FM1 firmware (fm1-base app)

Status: **source written, not yet built for the FM-1.** What has been verified, and what has not:

| Check | State |
| --- | --- |
| Protocol codec (`dcs_proto.c`) byte-identical to Python (`dcsfm1/protocol.py`) | verified (`test/test_proto.c`, MSVC, 6 golden vectors incl. 512-byte payload) |
| App logic (`app.c`): HELLO/caps handshake, input ids, events + sequence numbers, long press, pot hysteresis, event queue overflow, display parsing, link states | verified on a host with a **stubbed platform** (`test/test_app.c`) and cross-checked against the Python Mapper (`tests/test_firmware_logic.py`) |
| `app.c` compiles against the real fm1-base platform (`plat.h`, `gfx.c`) | **not verified** — needs `tools/build.py` |
| JieLi toolchain build (`.fwsc`), size budget (581 KB / 96 KB) | **not verified** |
| Runs on an FM-1 (display, input scan, USB-MIDI SysEx) | **not verified**; flashing is forbidden until backup + restore are verified per device (spec 3.2) |

## Input ids (shared with `dcsfm1/device.py`)

buttons `1..14` (= `B_*` + 1), encoders `20..26` (= `EN_*` + 20), MASTER `30`, keys `32..58`.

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
