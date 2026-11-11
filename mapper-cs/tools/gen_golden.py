"""Writes golden.json: values produced by the Python reference implementation (dcsfm1/).

The C# port (DcsFm1.Core) must reproduce every value byte for byte. Re-run after any change of
the Python protocol code:  python mapper-cs/tools/gen_golden.py
"""
import json
import os
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.abspath(os.path.join(HERE, "..", ".."))
sys.path.insert(0, ROOT)

from dcsfm1 import messages as m  # noqa: E402
from dcsfm1 import protocol as p  # noqa: E402

OUT = os.path.join(HERE, "..", "tests", "DcsFm1.Core.Tests", "golden.json")


def hx(b: bytes) -> str:
    return b.hex()


def pattern(n: int, seed: int) -> bytes:
    return bytes((i * 37 + seed) & 0xFF for i in range(n))


def main() -> None:
    g = {}
    inputs = [b"", b"123456789", bytes([0xFF] * 6), pattern(40, 3), pattern(512, 200)]
    g["crc8"] = [{"in": hx(i), "out": p.crc8(i)} for i in inputs]
    g["pack7"] = [{"raw": hx(pattern(n, 200)), "packed": hx(p.pack7(pattern(n, 200)))} for n in (0, 1, 6, 7, 8, 13, 14, 15, 40)]
    cases = [(0x10, bytes([3, 1, 1, 0x0C, 4])), (0x03, b""), (0x01, pattern(24, 1)),
             (0x20, bytes.fromhex("0000 0A") + b"INST LIGHT" + b"\x0265\x01%"), (0x21, pattern(512, 200)),
             (0x30, bytes([0xFF] * 6)), (0x22, bytes([2]))]
    g["frames"] = [{"type": t, "payload": hx(pl), "frame": hx(p.encode(t, pl))} for t, pl in cases]
    good = p.encode(0x30, bytes([1, 2, 3, 4, 5, 6]))
    bad_crc = bytearray(good)
    bad_crc[10] ^= 1
    high = bytearray(good)
    high[9] |= 0x80
    g["bad_frames"] = [
        {"frame": hx(bytes(bad_crc)), "kind": "crc"},
        {"frame": hx(bytes(high)), "kind": "format"},
        {"frame": hx(good[:-2] + b"\xF7"), "kind": "format"},
        {"frame": hx(b"\xF0\x7E\x00\x00\xF7"), "kind": "format"},
    ]
    stream = b"\x11\x22" + bytes(bad_crc) + good[:6] + good
    ps = p.FrameParser()
    out = list(ps.feed(stream))
    g["parser"] = {"stream": hx(stream), "frames": [{"type": t, "payload": hx(pl)} for t, pl in out],
                   "crc_errors": ps.crc_errors, "bad_frames": ps.bad_frames}

    msgs = []
    for ev in [m.InputEvent(3, 1, 1, 0x040C), m.InputEvent(20, 1, -3, 7), m.InputEvent(255, 2, 127, 65535)]:
        msgs.append({"kind": "input_event", "args": [ev.input_id, ev.kind, ev.value, ev.sequence], "hex": hx(ev.encode())})
    for d in [m.DisplayUpdate(0, "INST LIGHT", "65", "%"),
              m.DisplayUpdate(1, "A VERY LONG LABEL INDEED", "123456789012", "UNITS"),
              m.DisplayUpdate(2, "BRT", "50", "%", 0, m.W_KNOB, 128, 0),
              m.DisplayUpdate(3, "MASTER ARM", "ON", "", 1, m.W_BUTTON, 1, m.MODE_TOGGLE),
              m.DisplayUpdate(4, "café", "–", "")]:
        msgs.append({"kind": "display_update", "args": [d.page, d.label, d.value, d.unit, d.flags, d.widget, d.pos, d.mode],
                     "hex": hx(d.encode())})
    h = m.Hello(1, 0, 0, 1, 1, 0, 49, 1, bytes(range(8)))
    msgs.append({"kind": "hello", "args": [h.proto_major, h.proto_minor, h.fw_major, h.fw_minor, h.model_id, h.hw_rev,
                                           h.input_count, h.display_flags, hx(h.flash_uid)], "hex": hx(h.encode())})
    msgs.append({"kind": "hello_ack", "args": [5, 0, 0], "hex": hx(m.HelloAck(5, 0, 0).encode())})
    c = m.Capabilities([(1, 0), (20, 1), (30, 2)], 240, 240)
    msgs.append({"kind": "capabilities", "args": [[list(x) for x in c.inputs], 240, 240], "hex": hx(c.encode())})
    msgs.append({"kind": "heartbeat", "args": [123456, 65535], "hex": hx(m.Heartbeat(123456, 65535).encode())})
    msgs.append({"kind": "status", "args": [3, 9], "hex": hx(m.Status(3, 9).encode())})
    g["messages"] = msgs
    g["types"] = {k: getattr(m, k) for k in dir(m) if k.startswith("T_") and isinstance(getattr(m, k), int)}
    with open(OUT, "w", encoding="utf-8") as f:
        json.dump(g, f, indent=1)
    print("golden.json:", {k: len(v) if hasattr(v, "__len__") else v for k, v in g.items()})


if __name__ == "__main__":
    main()
