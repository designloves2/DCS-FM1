import os
import struct
import unittest

from dcsfm1 import messages as m
from dcsfm1.dcsbios import catalog as cat
from dcsfm1.dcsbios.catalog import Catalog, Control, InputSpec, OutputSpec
from dcsfm1.dcsbios.export import SYNC, ExportDecoder, StateCache
from dcsfm1.engine import STALE_TEXT, MappingEngine
from dcsfm1.mapping import (Action, DeviceProfile, DisplayCfg, Mapping, Profile,
                            from_json, to_json, validate)

DEV = "aa" * 8
OUT = OutputSpec(0x100, 0xFFFF, 0, 65535, "integer")


def make_catalog():
    c = Catalog("T")
    c.controls = {
        "KNOB": Control("KNOB", "C", "dial", "knob", [
            InputSpec("set_state", max_value=65535),
            InputSpec("variable_step", max_value=65535, suggested_step=3200)], [OUT]),
        "SW": Control("SW", "C", "sw", "switch", [
            InputSpec("fixed_step"), InputSpec("action", argument="TOGGLE")]),
        "PB": Control("PB", "C", "pb", "pushbutton", [InputSpec("set_state", max_value=1)]),
        "RO": Control("RO", "C", "led", "output only", [], [OUT]),
    }
    return c


def profile(*mappings):
    return Profile("T", devices=[DeviceProfile(DEV, "A", list(mappings))])


def enc(delta, n=3, seq=0):
    return m.InputEvent(n, m.KIND_ENCODER, delta, seq)


class Harness:
    def __init__(self, mappings, synced=True, ok=True):
        self.sent, self.shown = [], []
        if len(mappings) > 1 and not any(x.input_id == 4 and x.input_type == "encoder"
                                         for x in mappings):
            for i, x in enumerate(mappings):
                x.display.page = i  # one display page per mapping
        self.dec = ExportDecoder()
        if synced:
            self.dec.feed(SYNC + struct.pack("<HH", 0x100, 2) + struct.pack("<H", 42))
        self.eng = MappingEngine(profile(*mappings), make_catalog(),
                                 lambda b: (self.sent.append(b), ok)[1],
                                 StateCache(self.dec), lambda u, d: self.shown.append(d))


def knob_map(**kw):
    return Mapping("m1", "encoder", 3, "KNOB", Action("INC", 1), Action("DEC", 1), **kw)


class EngineTests(unittest.TestCase):
    def test_blocked_until_run_and_sync(self):
        h = Harness([knob_map()], synced=False)
        self.assertEqual(h.eng.on_input(DEV, enc(1)), 0)       # stopped
        self.assertEqual(h.eng.run(), [])
        self.assertEqual(h.eng.on_input(DEV, enc(1)), 0)       # not synced
        h.dec.feed(SYNC)
        self.assertEqual(h.eng.on_input(DEV, enc(1)), 1)
        h.eng.stop()
        self.assertEqual(h.eng.on_input(DEV, enc(1)), 0)
        self.assertEqual(h.sent, [b"KNOB +3200\n"])

    def test_encoder_direction_invert_count(self):
        h = Harness([knob_map(invert=True)])
        h.eng.run()
        h.eng.on_input(DEV, enc(2))
        h.eng.on_input(DEV, enc(-1))
        self.assertEqual(h.sent, [b"KNOB -6400\n", b"KNOB +3200\n"])

    def test_fixed_step_toggle_press_release(self):
        h = Harness([
            Mapping("a", "encoder", 3, "SW", Action("INC"), Action("DEC")),
            Mapping("b", "button", 4, "SW", press=Action("TOGGLE")),
            Mapping("c", "button", 5, "PB", press=Action("PRESS"), release=Action("RELEASE"))])
        h.eng.run()
        h.eng.on_input(DEV, enc(3))
        h.eng.on_input(DEV, m.InputEvent(4, m.KIND_BUTTON, 1, 1))
        h.eng.on_input(DEV, m.InputEvent(4, m.KIND_BUTTON, 0, 2))   # no release action
        h.eng.on_input(DEV, m.InputEvent(5, m.KIND_BUTTON, 1, 3))
        h.eng.on_input(DEV, m.InputEvent(5, m.KIND_BUTTON, 0, 4))
        self.assertEqual(h.sent, [b"SW INC\n"] * 3 + [b"SW TOGGLE\n", b"PB 1\n", b"PB 0\n"])

    def test_pot_and_cycle(self):
        h = Harness([
            Mapping("p", "pot", 30, "KNOB"),
            Mapping("c", "button", 6, "KNOB", press=Action("CYCLE", values=[0, 100, 200]))])
        h.eng.pot_interval_s = 0  # throttling is covered in RateLimitTests
        h.eng.run()
        h.eng.on_input(DEV, m.InputEvent(30, m.KIND_POT, 127, 0))
        h.eng.on_input(DEV, m.InputEvent(30, m.KIND_POT, 0, 1))
        for _ in range(4):
            h.eng.on_input(DEV, m.InputEvent(6, m.KIND_BUTTON, 1, 2))
        self.assertEqual(h.sent, [b"KNOB 65535\n", b"KNOB 0\n", b"KNOB 0\n",
                                  b"KNOB 100\n", b"KNOB 200\n", b"KNOB 0\n"])

    def test_send_failure_not_counted_as_success(self):
        h = Harness([knob_map()], ok=False)
        h.eng.run()
        self.assertEqual(h.eng.on_input(DEV, enc(1)), 0)
        self.assertEqual(h.eng.sent, 0)

    def test_unmapped_input_ignored(self):
        h = Harness([knob_map()])
        h.eng.run()
        self.assertEqual(h.eng.on_input(DEV, enc(1, n=9)), 0)
        self.assertEqual(h.eng.on_input("bb" * 8, enc(1)), 0)

    def test_display_fresh_stale_and_dedupe(self):
        h = Harness([knob_map(display=DisplayCfg(label="BRT", unit="%", widget="text"))])
        h.eng.run()
        self.assertEqual(h.eng.refresh_displays(), 1)
        self.assertEqual((h.shown[0].label, h.shown[0].value, h.shown[0].flags), ("BRT", "42", 0))
        self.assertEqual(h.eng.refresh_displays(), 0)           # unchanged
        h.dec.last_frame_time -= 10                              # stream went quiet
        self.assertEqual(h.eng.refresh_displays(), 1)
        self.assertEqual((h.shown[-1].value, h.shown[-1].flags), (STALE_TEXT, 1))


class DisplayModeTests(unittest.TestCase):
    def build(self, mode):
        self.t = [0.0]
        self.shown = []
        self.dec = ExportDecoder()
        self.dec.feed(SYNC + struct.pack("<HHH", 0x100, 2, 42)[:4] + struct.pack("<H", 42))
        mp = knob_map(display=DisplayCfg(label="BRT", mode=mode, hold_s=2.0, widget="text"))
        self.eng = MappingEngine(profile(mp), make_catalog(), lambda b: True,
                                 StateCache(self.dec, stale_after_s=1e9),
                                 lambda u, d: self.shown.append(d), clock=lambda: self.t[0])
        self.assertEqual(self.eng.run(), [])

    def test_on_input_shows_then_blanks(self):
        self.build("on_input")
        self.eng.refresh_displays()
        self.assertEqual((self.shown[-1].value, self.shown[-1].flags), ("", 2))
        self.eng.on_input(DEV, enc(1))
        self.eng.refresh_displays()
        self.assertEqual((self.shown[-1].value, self.shown[-1].flags), ("42", 0))
        self.t[0] = 3.0
        self.eng.refresh_displays()
        self.assertEqual(self.shown[-1].flags, 2)

    def test_on_change_waits_for_change(self):
        self.build("on_change")
        self.eng.refresh_displays()
        self.assertEqual(self.shown[-1].flags, 2)
        self.dec.feed(SYNC + struct.pack("<HH", 0x100, 2) + struct.pack("<H", 50))
        self.eng.refresh_displays()
        self.assertEqual(self.shown[-1].value, "50")
        self.dec.feed(SYNC + struct.pack("<HH", 0x100, 2) + struct.pack("<H", 42))
        self.eng.refresh_displays()
        self.assertEqual(self.shown[-1].value, "42")       # stays visible once changed

    def test_bad_mode_rejected(self):
        self.build("always")
        p = profile(knob_map(display=DisplayCfg(mode="sometimes")))
        self.assertTrue(any("mode" in e for e in validate(p, make_catalog())))


class WidgetTests(unittest.TestCase):
    """Big display widgets for glanceable use: knob position, button state, FOCUS."""

    def build(self, mappings, value=0x8000):
        self.t = [0.0]
        self.shown, self.focused = [], []
        self.dec = ExportDecoder()
        self.dec.feed(SYNC + struct.pack("<HH", 0x100, 2) + struct.pack("<H", value))
        self.eng = MappingEngine(profile(*mappings), make_catalog(), lambda b: True,
                                 StateCache(self.dec, stale_after_s=1e9),
                                 lambda u, d: self.shown.append(d),
                                 lambda u, p: self.focused.append(p), clock=lambda: self.t[0])
        self.assertEqual(self.eng.run(), [])

    def last(self):
        return self.shown[-1]

    def test_knob_position_and_percent(self):
        self.build([knob_map(display=DisplayCfg(label="BRT"))])
        self.eng.refresh_displays()
        u = self.last()
        self.assertEqual((u.widget, u.pos, u.value, u.unit), (m.W_KNOB, 128, "50", "%"))
        self.dec.feed(SYNC + struct.pack("<HH", 0x100, 2) + struct.pack("<H", 65535))
        self.eng.refresh_displays()
        self.assertEqual((self.last().pos, self.last().value), (255, "100"))

    def test_knob_stale_keeps_position_marks_stale(self):
        self.build([knob_map(display=DisplayCfg(label="BRT"))])
        self.eng.refresh_displays()
        self.dec.last_frame_time -= 1e12                    # stream gone
        self.eng.cache.stale_after_s = 1.0
        self.eng.refresh_displays()
        u = self.last()
        self.assertEqual((u.value, u.flags & 1, u.pos), ("----", 1, 128))

    def test_toggle_button_follows_dcs_state(self):
        mp = Mapping("b", "button", 4, "SW", press=Action("TOGGLE"), display=DisplayCfg(label="MASTER ARM"))
        self.build([mp])
        ctrl = self.eng.catalog.controls["SW"]
        ctrl.outputs = [OUT]                                # give the switch a state output
        self.eng.refresh_displays()
        u = self.last()
        self.assertEqual((u.widget, u.mode, u.pos, u.value), (m.W_BUTTON, m.MODE_TOGGLE, 1, "ON"))
        self.dec.feed(SYNC + struct.pack("<HH", 0x100, 2) + struct.pack("<H", 0))
        self.eng.refresh_displays()
        self.assertEqual((self.last().pos, self.last().value), (0, "OFF"))

    def test_click_button_lit_only_while_held(self):
        mp = Mapping("c", "button", 5, "PB", press=Action("PRESS"), release=Action("RELEASE"),
                     display=DisplayCfg(label="WPN"))
        self.build([mp])
        self.eng.refresh_displays()
        self.assertEqual((self.last().mode, self.last().pos), (m.MODE_CLICK, 0))
        self.eng.on_input(DEV, m.InputEvent(5, m.KIND_BUTTON, 1, 0))
        self.eng.refresh_displays()
        self.assertEqual(self.last().pos, 1)
        self.eng.on_input(DEV, m.InputEvent(5, m.KIND_BUTTON, 0, 1))
        self.eng.refresh_displays()
        self.assertEqual(self.last().pos, 0)

    def test_focus_sent_for_operated_page_only(self):
        a = knob_map(display=DisplayCfg(label="A", page=0))
        b = Mapping("b", "button", 5, "PB", press=Action("PRESS"), release=Action("RELEASE"),
                    display=DisplayCfg(label="B", page=3))
        self.build([a, b])
        self.eng.on_input(DEV, enc(1))
        self.eng.on_input(DEV, m.InputEvent(5, m.KIND_BUTTON, 1, 0))
        self.eng.on_input(DEV, enc(1, n=9))                 # unmapped: no focus
        self.assertEqual(self.focused, [0, 3])

    def test_control_without_output_uses_virtual_knob(self):
        mp = Mapping("v", "encoder", 3, "SW", Action("INC"), Action("DEC"), display=DisplayCfg(label="X"))
        self.build([mp])
        for _ in range(4):
            self.eng.on_input(DEV, enc(1))
        self.eng.refresh_displays()
        self.assertEqual(self.last().pos, round(255 * 0.2))

    def test_widget_message_roundtrip_and_spec_example_unchanged(self):
        u = m.DisplayUpdate(2, "BRT", "50", "%", 0, m.W_KNOB, 128, 0)
        self.assertEqual(m.DisplayUpdate.decode(u.encode()), u)
        old = m.DisplayUpdate(0, "INST LIGHT", "65", "%")        # no trailer: spec 7.4 bytes
        self.assertEqual(old.encode(), bytes.fromhex("00 00 0A") + b"INST LIGHT\x0265\x01%")


class RateLimitTests(unittest.TestCase):
    def build(self, mappings, **kw):
        self.t = [0.0]
        self.sent = []
        dec = ExportDecoder()
        dec.feed(SYNC)
        self.eng = MappingEngine(profile(*mappings), make_catalog(),
                                 lambda b: (self.sent.append(b), True)[1],
                                 StateCache(dec), None, clock=lambda: self.t[0], **kw)
        self.assertEqual(self.eng.run(), [])

    def test_pot_throttled_latest_value_wins(self):
        self.build([Mapping("p", "pot", 30, "KNOB")])
        for v in (10, 20, 30, 127):
            self.eng.on_input(DEV, m.InputEvent(30, m.KIND_POT, v, 0))
            self.t[0] += 0.005
        self.assertEqual(len(self.sent), 1)
        self.assertEqual(self.eng.flush_pending(), 0)      # interval not elapsed
        self.t[0] += 0.05
        self.assertEqual(self.eng.flush_pending(), 1)
        self.assertEqual(self.sent[-1], b"KNOB 65535\n")   # newest, not 20/30
        self.assertEqual(self.eng.flush_pending(), 0)

    def test_encoder_burst_limited_buttons_never(self):
        self.build([knob_map(), Mapping("b", "button", 6, "PB", press=Action("PRESS"),
                                        release=Action("RELEASE"),
                                        display=DisplayCfg(page=1))],
                   rate_per_s=10, burst=5)
        for _ in range(50):
            self.eng.on_input(DEV, enc(1))
        self.assertEqual(len(self.sent), 5)
        self.assertEqual(self.eng.throttled, 45)
        for _ in range(20):
            self.eng.on_input(DEV, m.InputEvent(6, m.KIND_BUTTON, 1, 0))
            self.eng.on_input(DEV, m.InputEvent(6, m.KIND_BUTTON, 0, 0))
        self.assertEqual(len(self.sent), 45)               # every press/release sent
        self.t[0] += 1.0                                    # bucket refills
        self.assertEqual(self.eng.on_input(DEV, enc(1)), 1)


class ValidationTests(unittest.TestCase):
    def test_errors_block_run(self):
        bad = [
            Mapping("a", "encoder", 1, "NOPE", Action("INC")),
            Mapping("b", "encoder", 2, "RO", Action("INC")),
            Mapping("c", "button", 3, "PB", press=Action("TOGGLE")),
            Mapping("d", "encoder", 4, "KNOB", Action("INC", 0)),
            Mapping("e", "button", 5, "PB", press=Action("SET", value=7)),
            Mapping("f", "encoder", 4, "KNOB", Action("INC")),
            Mapping("g", "encoder", 6, "KNOB"),
        ]
        h = Harness(bad)
        errs = h.eng.run()
        self.assertGreaterEqual(len(errs), 7, errs)
        self.assertFalse(h.eng.running)

    def test_disconnected_device(self):
        h = Harness([knob_map()])
        self.assertTrue(h.eng.run(connected=set()))

    def test_duplicate_display_page(self):
        errs = validate(profile(knob_map(),
                                Mapping("z", "button", 9, "PB", press=Action("PRESS"))),
                        make_catalog())
        self.assertTrue(any("page" in e for e in errs))

    def test_json_roundtrip(self):
        p = profile(knob_map(invert=True, display=DisplayCfg(label="BRT", page=2)))
        self.assertEqual(from_json(to_json(p)), p)
        with self.assertRaises(ValueError):
            from_json('{"schema_version": "9.9", "profile_name": "x"}')

    @unittest.skipUnless(os.path.isfile(os.path.join(cat.json_dir(), "FA-18C_hornet.json")),
                         "DCS-BIOS not installed")
    def test_real_hornet_controls_resolve(self):
        c = cat.load_module("FA-18C_hornet")
        step = next(x for x in c.controls.values()
                    if any(i.interface == "variable_step" for i in x.inputs))
        fixed = next(x for x in c.controls.values()
                     if any(i.interface == "fixed_step" for i in x.inputs)
                     and not any(i.interface == "variable_step" for i in x.inputs))
        p = profile(
            Mapping("a", "encoder", 1, step.identifier, Action("INC"), Action("DEC"),
                    display=DisplayCfg(page=0)),
            Mapping("b", "encoder", 2, fixed.identifier, Action("INC"), Action("DEC"),
                    display=DisplayCfg(page=1)))
        self.assertEqual(validate(p, c), [])


if __name__ == "__main__":
    unittest.main()
