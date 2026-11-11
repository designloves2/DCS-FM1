"""Writes golden_engine.json: scenarios run by the Python reference engine (dcsfm1/engine.py).

A scenario = catalog + profile + engine settings + steps (time, DCS-BIOS export data, inputs, refresh...).
For every step the Python run records what was sent to DCS-BIOS, shown on the device, and focused.
The C# engine must replay the same steps and produce the same records.

    python mapper-cs/tools/gen_golden_engine.py
"""
import json
import os
import random
import struct
import sys
import types

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.abspath(os.path.join(HERE, "..", ".."))
sys.path.insert(0, ROOT)

from dcsfm1 import messages as m  # noqa: E402
from dcsfm1.dcsbios import catalog as C  # noqa: E402
from dcsfm1.dcsbios import export as EX  # noqa: E402
from dcsfm1.dcsbios.export import SYNC, ExportDecoder, StateCache  # noqa: E402
from dcsfm1.engine import MappingEngine  # noqa: E402
from dcsfm1.mapping import (DisplayCfg, Mapping, Action, default_actions, from_json, to_json,  # noqa: E402
                            validate, Profile, DeviceProfile)

OUT = os.path.join(HERE, "..", "tests", "DcsFm1.Core.Tests", "golden_engine.json")
UA, UB = "aa" * 8, "bb" * 8


def out_spec(addr, mask=0xFFFF, shift=0, mx=65535, typ="integer", length=None):
    return {"address": addr, "mask": mask, "shift_by": shift, "max_value": mx, "type": typ, "max_length": length}


CATALOG = [
    {"id": "KNOB", "inputs": [{"interface": "set_state", "max_value": 65535},
                              {"interface": "variable_step", "max_value": 65535, "suggested_step": 3200}],
     "outputs": [out_spec(0x100)]},
    {"id": "KNOB2", "inputs": [{"interface": "set_state", "max_value": 65535},
                               {"interface": "variable_step", "max_value": 65535, "suggested_step": 1000}],
     "outputs": [out_spec(0x102, 0x00F0, 4, 15)]},
    {"id": "SW3", "inputs": [{"interface": "fixed_step"}], "outputs": [out_spec(0x104, 0x0003, 0, 2)]},
    {"id": "TOG", "inputs": [{"interface": "action", "argument": "TOGGLE"}], "outputs": [out_spec(0x106, 0x0001, 0, 1)]},
    {"id": "TOGNO", "inputs": [{"interface": "action", "argument": "TOGGLE"}], "outputs": []},
    {"id": "PB", "inputs": [{"interface": "set_state", "max_value": 1}], "outputs": [out_spec(0x108, 0x0001, 0, 1)]},
    {"id": "PBNO", "inputs": [{"interface": "set_state", "max_value": 1}], "outputs": []},
    {"id": "RO", "inputs": [], "outputs": [out_spec(0x10A)]},
    {"id": "NOOUT", "inputs": [{"interface": "variable_step", "max_value": 65535, "suggested_step": 3200}], "outputs": []},
    {"id": "STRIN", "inputs": [{"interface": "set_state", "max_value": 9}], "outputs": [out_spec(0x200, 0, 0, 0, "string", 8)]},
]
EXPORT_ADDRS = [0x100, 0x102, 0x104, 0x106, 0x108, 0x10A]


def build_catalog():
    cat = C.Catalog("T")
    for c in CATALOG:
        cat.controls[c["id"]] = C.Control(
            c["id"], "cat", "t", "desc " + c["id"].lower(),
            [C.InputSpec(i["interface"], "", i.get("max_value"), i.get("suggested_step"), i.get("argument")) for i in c["inputs"]],
            [C.OutputSpec(o["address"], o["mask"], o["shift_by"], o["max_value"], o["type"], o["max_length"]) for o in c["outputs"]])
    return cat


def A(a, step=1, value=None, values=None):
    return Action(a, step, value, values or [])


def profile():
    d = lambda **k: DisplayCfg(**k)
    a = [
        Mapping("e20", "encoder", 20, "KNOB", A("INC"), A("DEC"), display=d(label="BRT", page=0)),
        Mapping("e21", "encoder", 21, "KNOB2", A("INC", 2), A("DEC"), display=d(label="A VERY LONG LABEL NAME", unit="X", page=1)),
        Mapping("e22", "encoder", 22, "SW3", A("INC"), A("DEC"), display=d(label="SW", page=2)),
        Mapping("e23", "encoder", 23, "NOOUT", A("INC"), A("DEC"), invert=True, display=d(label="VIRT", page=3)),
        Mapping("b1", "button", 1, "TOG", press=A("TOGGLE"), display=d(label="TOGGLE", page=4)),
        Mapping("b2", "button", 2, "PB", press=A("PRESS"), release=A("RELEASE"), display=d(label="CLICK", page=5)),
        Mapping("b3", "button", 3, "PBNO", press=A("PRESS"), release=A("RELEASE"), long_press=A("SET", value=1),
                display=d(label="NOOUT", page=6)),
        Mapping("b4", "button", 4, "KNOB", press=A("CYCLE", values=[0, 100, 200]),
                display=d(label="CYCLE", page=7, mode="on_input", hold_s=1.5)),
        Mapping("b5", "button", 5, "TOGNO", press=A("TOGGLE"), display=d(label="TXT", page=8, widget="text")),
        Mapping("p30", "pot", 30, "KNOB2", display=d(label="POT", page=9, mode="on_change")),
        Mapping("b6", "button", 6, "STRIN", press=A("SET", value=7), display=d(label="STR", page=11, show_unit=False)),
    ]
    b = [
        Mapping("e20", "encoder", 20, "KNOB", A("INC"), A("DEC"), display=d(enabled=False)),
        Mapping("p30", "pot", 30, "KNOB", invert=True, display=d(label="BPOT", page=0, show_label=False)),
        Mapping("b1", "button", 1, "TOG", press=A("TOGGLE"), display=d(label="B1", page=1, show_value=False)),
    ]
    return Profile("S", devices=[DeviceProfile(UA, "Dev A", a), DeviceProfile(UB, "Dev B", b)])


class Sim:
    def __init__(self, cat, prof, cfg):
        self.t = 0.0
        EX.time = types.SimpleNamespace(monotonic=lambda: self.t)
        self.cat = cat
        self.dec = ExportDecoder()
        self.sent, self.shown, self.focus = [], [], []
        self.fail_next_send = False

        def send(b):
            if self.fail_next_send:
                self.fail_next_send = False
                return False
            self.sent.append(b.hex())
            return True

        self.eng = MappingEngine(
            prof, cat, send, StateCache(self.dec, cfg.get("stale_after_s", 2.0)),
            lambda u, up: self.shown.append([u, up.encode().hex()]), lambda u, p: self.focus.append([u, p]),
            allow_before_sync=cfg.get("allow_before_sync", False), clock=lambda: self.t,
            pot_interval_s=cfg.get("pot_interval_s", 0.033), rate_per_s=cfg.get("rate_per_s", 300.0), burst=cfg.get("burst", 60))

    def step(self, s):
        op = s["op"]
        ret = None
        if op == "time":
            self.t = s["t"]
        elif op == "export":
            self.dec.feed(bytes.fromhex(s["hex"]))
        elif op == "run":
            ret = self.eng.run(set(s["connected"]) if s.get("connected") is not None else None)
        elif op == "stop":
            self.eng.stop()
        elif op == "input":
            self.fail_next_send = bool(s.get("fail_send"))
            ret = self.eng.on_input(s["dev"], m.InputEvent(s["id"], s["kind"], s["value"], 0))
            self.fail_next_send = False
        elif op == "refresh":
            ret = self.eng.refresh_displays()
        elif op == "flush":
            ret = self.eng.flush_pending()
        elif op == "offline":
            self.eng.set_offline(s["dev"], s["on"])
        else:
            raise ValueError(op)
        rec = {"ret": ret, "sent": self.sent, "shown": self.shown, "focus": self.focus}
        self.sent, self.shown, self.focus = [], [], []
        return rec

    def totals(self):
        e = self.eng
        return {"sent": e.sent, "rejected": e.rejected, "blocked": e.blocked, "throttled": e.throttled, "log": len(e.log)}


def frame(writes):
    out = SYNC
    for a, v in writes:
        out += struct.pack("<HH", a, 2) + struct.pack("<H", v)
    return out.hex()


def mk(name, steps, cfg=None, prof=None):
    cfg = cfg or {}
    prof = prof or profile()
    sim = Sim(build_catalog(), prof, cfg)
    records = [sim.step(s) for s in steps]
    return {"name": name, "cfg": cfg, "profile": json.loads(to_json(prof)), "steps": steps,
            "expected": records, "totals": sim.totals()}


def I(dev, id_, kind, value, **kw):
    return {"op": "input", "dev": dev, "id": id_, "kind": kind, "value": value, **kw}


def basic_steps():
    T = lambda t: {"op": "time", "t": t}
    s = [{"op": "run", "connected": [UA]}, {"op": "run", "connected": [UA, UB]}, T(0.0),
         I(UA, 20, 1, 1),                                    # not synced yet -> blocked
         {"op": "export", "hex": frame([(0x100, 32768), (0x102, 0x0050), (0x104, 1), (0x106, 1), (0x108, 0), (0x10A, 7)])},
         {"op": "refresh"}, I(UA, 20, 1, 1), I(UA, 20, 1, -2), I(UA, 20, 1, 3), I(UA, 21, 1, 2), I(UA, 21, 1, -1),
         I(UA, 22, 1, 3), I(UA, 22, 1, -12), I(UA, 23, 1, 5), I(UA, 23, 1, -2), {"op": "refresh"},
         I(UA, 1, 0, 1), {"op": "refresh"}, I(UA, 1, 0, 0), I(UA, 2, 0, 1), {"op": "refresh"}, I(UA, 2, 0, 0),
         I(UA, 3, 0, 1), I(UA, 3, 0, 2), I(UA, 3, 0, 0), I(UA, 4, 0, 1), I(UA, 4, 0, 1), I(UA, 4, 0, 1), I(UA, 4, 0, 1),
         {"op": "refresh"}, T(1.0), {"op": "refresh"}, T(2.0), {"op": "refresh"}, I(UA, 5, 0, 1), I(UA, 6, 0, 1),
         I(UA, 30, 2, 64), I(UA, 30, 2, 100), {"op": "flush"}, T(2.5), {"op": "flush"}, {"op": "refresh"},
         I(UA, 24, 1, 1), I(UA, 99, 1, 1), I(UB, 30, 2, 127), I(UB, 1, 0, 1), I(UB, 20, 1, 1), {"op": "refresh"},
         {"op": "export", "hex": frame([(0x100, 65535), (0x102, 0x00F0), (0x106, 0)])}, {"op": "refresh"},
         T(10.0), {"op": "refresh"}, {"op": "export", "hex": frame([(0x100, 100)])}, {"op": "refresh"},
         {"op": "offline", "dev": UA, "on": True}, I(UA, 20, 1, 1), {"op": "refresh"}, {"op": "offline", "dev": UA, "on": False},
         {"op": "refresh"}, I(UA, 20, 1, 1, fail_send=True), {"op": "stop"}, I(UA, 20, 1, 1), {"op": "refresh"}, {"op": "flush"}]
    return s


def burst_steps():
    s = [{"op": "run", "connected": None}, {"op": "time", "t": 0.0}, {"op": "export", "hex": frame([(0x100, 0)])}]
    for _ in range(80):
        s.append(I(UA, 20, 1, 1))
    for k in range(20):
        s.append({"op": "time", "t": 0.001 * k})
        s.append(I(UA, 1, 0, 1))
        s.append(I(UA, 1, 0, 0))
    s.append({"op": "time", "t": 5.0})
    s.append(I(UA, 20, 1, 1))
    return s


def fuzz_steps(seed, n):
    rnd = random.Random(seed)
    devs = [(UA, [(20, 1), (21, 1), (22, 1), (23, 1), (24, 1), (1, 0), (2, 0), (3, 0), (4, 0), (5, 0), (6, 0), (30, 2), (77, 1)]),
            (UB, [(20, 1), (30, 2), (1, 0)])]
    s = [{"op": "run", "connected": None}]
    t = 0.0
    for _ in range(n):
        r = rnd.random()
        t += rnd.choice([0.0, 0.001, 0.01, 0.05, 0.2, 1.0, 3.0]) if rnd.random() < 0.6 else 0.0
        s.append({"op": "time", "t": round(t, 6)})
        if r < 0.45:
            dev, ins = rnd.choice(devs)
            id_, kind = rnd.choice(ins)
            val = rnd.choice([1, -1, 2, -3, 8, -9, 0]) if kind == 1 else rnd.choice([0, 1, 1, 0, 2]) if kind == 0 else rnd.randrange(0, 128)
            s.append(I(dev, id_, kind, val))
        elif r < 0.60:
            s.append({"op": "export", "hex": frame([(a, rnd.choice([0, 1, 2, 3, 0x50, 0xF0, 100, 32768, 65535, rnd.randrange(65536)]))
                                                    for a in rnd.sample(EXPORT_ADDRS, rnd.randrange(0, 5))])})
        elif r < 0.85:
            s.append({"op": "refresh"})
        elif r < 0.92:
            s.append({"op": "flush"})
        elif r < 0.95:
            s.append({"op": "offline", "dev": rnd.choice([UA, UB]), "on": rnd.random() < 0.5})
        elif r < 0.97:
            s.append({"op": "stop"})
        else:
            s.append({"op": "run", "connected": None})
    return s


def validation_cases():
    cat = build_catalog()
    cases = []

    def add(label, prof, connected=None):
        cases.append({"label": label, "profile": json.loads(to_json(prof)), "connected": connected,
                      "errors": validate(prof, cat, set(connected) if connected is not None else None)})

    add("good", profile(), [UA, UB])
    add("disconnected", profile(), [UA])
    d = lambda **k: DisplayCfg(**k)
    bad = Profile("bad", devices=[DeviceProfile(UA, "", [
        Mapping("a", "encoder", 1, "NOPE", A("INC")),
        Mapping("b", "encoder", 2, "RO", A("INC")),
        Mapping("c", "button", 3, "PB", press=A("TOGGLE")),
        Mapping("d", "encoder", 4, "KNOB", A("INC", 0)),
        Mapping("e", "button", 5, "PB", press=A("SET", value=7)),
        Mapping("f", "encoder", 4, "KNOB", A("INC")),
        Mapping("g", "encoder", 6, "KNOB"),
        Mapping("h", "knob", 7, "KNOB", A("INC")),
        Mapping("i", "button", 8, "PB", press=A("BOGUS")),
        Mapping("j", "button", 9, "KNOB", press=A("CYCLE", values=[0, 70000])),
        Mapping("k", "button", 10, "PB", press=A("CYCLE")),
        Mapping("l", "pot", 11, "TOG"),
        Mapping("m", "button", 12, "PB", press=A("PRESS"), display=d(mode="sometimes", page=3)),
        Mapping("n", "button", 13, "PB", press=A("PRESS"), display=d(page=3)),
        Mapping("o", "button", 14, "PB"),
        Mapping("p", "encoder", 15, "NOOUT", A("INC", 1), None),
        Mapping("q", "button", 16, "PB", press=A("SET")),
    ])])
    add("many problems", bad, [UA])
    wrong = profile()
    wrong.schema_version = "9.9"
    add("schema", wrong, None)
    return cases


def default_action_cases():
    cat = build_catalog()
    out = []
    for c in cat.controls.values():
        for t in ("encoder", "button", "pot"):
            r = default_actions(t, c)
            out.append({"control": c.identifier, "input": t,
                        "actions": {k: {"action": v.action, "step": v.step, "value": v.value} for k, v in r.items()}})
    return out


def main():
    g = {"catalog": CATALOG,
         "scenarios": [mk("basic", basic_steps()),
                       mk("burst", burst_steps(), {"rate_per_s": 10.0, "burst": 5}),
                       mk("no_sync_wait", [{"op": "run", "connected": None}, I(UA, 20, 1, 1), {"op": "refresh"}], {"allow_before_sync": True}),
                       mk("fuzz1", fuzz_steps(1, 700)), mk("fuzz2", fuzz_steps(2, 700), {"stale_after_s": 0.5}),
                       mk("fuzz3", fuzz_steps(3, 700), {"rate_per_s": 20.0, "burst": 8, "pot_interval_s": 0.1})],
         "validation": validation_cases(), "default_actions": default_action_cases(),
         "profile_roundtrip": json.loads(to_json(profile()))}
    with open(OUT, "w", encoding="utf-8") as f:
        json.dump(g, f)
    n = sum(len(s["steps"]) for s in g["scenarios"])
    sent = sum(s["totals"]["sent"] for s in g["scenarios"])
    print(f"golden_engine.json: {len(g['scenarios'])} scenarios, {n} steps, {sent} datagrams sent, "
          f"{len(g['validation'])} validation cases")


if __name__ == "__main__":
    main()
