"""Writes golden_bios.json from the Python reference (dcsfm1/dcsbios): export decoding, command
building, text similarity, catalog parsing and search. The C# port must reproduce all of it.

    python mapper-cs/tools/gen_golden_bios.py
"""
import hashlib
import json
import os
import random
import struct
import sys
from difflib import SequenceMatcher

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.abspath(os.path.join(HERE, "..", ".."))
sys.path.insert(0, ROOT)

from dcsfm1.dcsbios import catalog as C  # noqa: E402
from dcsfm1.dcsbios.export import SYNC, ExportDecoder  # noqa: E402
from dcsfm1.dcsbios.transport import CommandError, build_command  # noqa: E402

OUT = os.path.join(HERE, "..", "tests", "DcsFm1.Core.Tests", "golden_bios.json")


def write(addr, data):
    return struct.pack("<HH", addr, len(data)) + data


def run_decoder(ops, probes):
    d = ExportDecoder()
    for op in ops:
        if "feed" in op:
            d.feed(bytes.fromhex(op["feed"]))
        elif "feed_bytewise" in op:
            for b in bytes.fromhex(op["feed_bytewise"]):
                d.feed(bytes([b]))
        elif op.get("reset"):
            d.reset()
    res = []
    for pr in probes:
        o = C.OutputSpec(pr["address"], pr.get("mask", 0xFFFF), pr.get("shift", 0), pr.get("max", 65535),
                         pr["type"], max_length=pr.get("length"))
        res.append(d.read_string(o) if pr["type"] == "string" else d.read_int(o))
    return {"ops": ops, "probes": probes, "values": res, "frames": d.frames, "dropped": d.dropped_bytes,
            "state_sha256": hashlib.sha256(bytes(d.state)).hexdigest()}


def export_cases():
    cases = []
    cases.append(run_decoder([{"feed": (SYNC + bytes([0x00, 0x10, 0x04, 0x00, 0x41, 0x2D, 0x31, 0x30])).hex()}],
                             [{"address": 0x1000, "type": "string", "length": 4}]))
    cases.append(run_decoder([{"feed": (SYNC + write(0x2000, struct.pack("<H", 0b10110000))).hex()}],
                             [{"address": 0x2000, "mask": 0b00110000, "shift": 4, "max": 3, "type": "integer"}]))
    stream = b"\x01\x02\x03" + SYNC + write(0x10, b"\xAA\xBB")
    cases.append(run_decoder([{"feed_bytewise": stream.hex()}], [{"address": 0x10, "type": "integer"}]))
    cases.append(run_decoder([{"feed": (SYNC + write(0, b"\x01\x02")[:5]).hex()}, {"reset": True},
                              {"feed": (SYNC + write(0x20, b"\x07\x00")).hex()}], [{"address": 0x20, "type": "integer"}]))
    cases.append(run_decoder([{"feed": (SYNC + write(0x100, b"F/A-18C\x00")).hex()}],
                             [{"address": 0x100, "type": "string", "length": 8}]))
    cases.append(run_decoder([{"feed": (SYNC + write(0xFFFE, b"\x01\x02\x03\x04")).hex()}], [{"address": 0xFFFE, "type": "integer"}]))
    rnd = random.Random(1234)                                  # a long noisy stream, fed in uneven chunks
    big = bytearray()
    for _ in range(400):
        if rnd.random() < 0.3:
            big += bytes(rnd.randrange(256) for _ in range(rnd.randrange(1, 9)))
        if rnd.random() < 0.2:
            big += b"\x55" * rnd.randrange(1, 7)
        big += SYNC
        for _ in range(rnd.randrange(0, 4)):
            a = rnd.randrange(0, 0x7F00) & ~1
            n = rnd.randrange(1, 20) * 2
            big += write(a, bytes(rnd.randrange(256) for _ in range(n)))
    ops, i = [], 0
    while i < len(big):
        k = rnd.randrange(1, 64)
        ops.append({"feed": bytes(big[i:i + k]).hex()})
        i += k
    cases.append(run_decoder(ops, [{"address": a * 2, "type": "integer"} for a in range(0, 8)]))
    return cases


def ctl(inputs):
    return C.Control("KNOB", "C", "dial", "d", [C.InputSpec(**i) for i in inputs])


def command_cases():
    knob = [{"interface": "set_state", "max_value": 65535},
            {"interface": "variable_step", "max_value": 65535, "suggested_step": 3200},
            {"interface": "action", "argument": "TOGGLE"}, {"interface": "fixed_step"}]
    tries = [("set_state", 100), ("set_state", 0), ("set_state", 65535), ("set_state", 65536), ("set_state", -1),
             ("set_state", "5"), ("variable_step", -3200), ("variable_step", 3200), ("variable_step", 0),
             ("variable_step", 70000), ("variable_step", "x"), ("action", "TOGGLE"), ("action", "OTHER"),
             ("fixed_step", "INC"), ("fixed_step", "DEC"), ("fixed_step", 1), ("fixed_step", "UP"),
             ("set_string", "x"), ("set_state", "1\nX 2")]
    out = []
    for iface, arg in tries:
        try:
            r = build_command(ctl(knob), iface, arg).hex()
            out.append({"iface": iface, "arg": arg, "result": r})
        except CommandError:
            out.append({"iface": iface, "arg": arg, "error": True})
    only_action = [{"interface": "action", "argument": "TOGGLE"}]
    for iface, arg in [("set_state", 1), ("action", "TOGGLE"), ("variable_step", 3200)]:
        try:
            out.append({"inputs": only_action, "iface": iface, "arg": arg, "result": build_command(ctl(only_action), iface, arg).hex()})
        except CommandError:
            out.append({"inputs": only_action, "iface": iface, "arg": arg, "error": True})
    return {"inputs": knob, "cases": out}


def ratio_cases():
    words = ["clt", "ctl", "cont", "brightness", "right", "brightnes", "control", "ddi", "left", "abc", "", "a", "master",
             "arm", "gear", "nose", "cabin", "temp", "ampcd", "brt", "knob", "switch", "light", "lights"]
    return [{"a": a, "b": b, "ratio": SequenceMatcher(None, a, b).ratio()} for a in words for b in words]


def synthetic_catalog():
    c = C.Catalog("T")
    for ident, desc, cat in [("LEFT_DDI_BRT_CTL", "Brightness Control Knob", "Left DDI"),
                             ("LEFT_DDI_CONT_CTL", "Contrast Control Knob", "Left DDI"),
                             ("RIGHT_DDI_CONT_CTL", "Contrast Control Knob", "Right DDI"),
                             ("AMPCD_CONT_CTL", "Contrast", "AMPCD"), ("FLIR_SW", "FLIR switch", "Sensors")]:
        c.controls[ident] = C.Control(ident, cat, "t", desc)
    return c


QUERIES = ["cont clt ddi", "cont ctl ddi", "CONT_CTL", "ddi_cont", "ctl cont ddi", "flir", "brightness", "brightnes ddi",
           "zzzzqq", "  ", "master arm", "gear", "ampcd brt", "hud", "fuel", "cont clt", "radar alt", "ufc 1",
           "left ddi pb", "emer jett"]


def search_cases(cat):
    return [{"q": q, "ids": [c.identifier for c in cat.search(q)]} for q in QUERIES]


def main():
    g = {"export": export_cases(), "commands": command_cases(), "ratio": ratio_cases(),
         "synthetic_search": search_cases(synthetic_catalog())}
    path = os.path.join(C.json_dir(), "FA-18C_hornet.json")
    if os.path.isfile(path):
        cat = C.load_module("FA-18C_hornet")
        pick = ["AMPCD_BRT_CTL", "AMPCD_PB_01", "MASTER_ARM_SW", "LEFT_DDI_BRT_CTL"]
        dump = lambda c: {"id": c.identifier, "category": c.category, "type": c.control_type, "desc": c.description,
                          "inputs": [[i.interface, i.description, i.max_value, i.suggested_step, i.argument] for i in c.inputs],
                          "outputs": [[o.address, o.mask, o.shift_by, o.max_value, o.type, o.max_length, o.description] for o in c.outputs]}
        g["hornet"] = {"count": len(cat.controls), "errors": len(cat.errors),
                       "first_ids": list(cat.controls)[:20], "picked": [dump(cat.controls[k]) for k in pick if k in cat.controls],
                       "search": search_cases(cat), "modules_has_hornet": "FA-18C_hornet" in C.list_modules()}
    with open(OUT, "w", encoding="utf-8") as f:
        json.dump(g, f, indent=1)
    print("golden_bios.json:", {k: (len(v) if hasattr(v, "__len__") else v) for k, v in g.items()})


if __name__ == "__main__":
    main()
