"""Runs the real firmware app inside fm1-base's host simulator (real plat.h / gfx.c, simulated
FM-1) and drives it with frames from the Python Mapper protocol.

Needs a prepared fm1-base checkout and a built simulator; skipped otherwise. Build (see
firmware/dcs_fm1/README.md):  CC=<gcc-like cc>  python tools/build.py dcs_fm1 --host
"""
import os
import subprocess
import tempfile
import unittest

from dcsfm1 import messages as m
from dcsfm1 import protocol as p
from dcsfm1.device import DeviceLink

FM1 = os.environ.get("FM1_BASE", r"C:\AI\fm1-firmware\fm1-base")
EXE = os.path.join(FM1, "dcs_fm1", "build", "host", "dcsfm1_host")
EXE = EXE + ".exe" if os.path.isfile(EXE + ".exe") else EXE


def sx(t, pl=b""):
    return "sysex " + p.encode(t, pl).hex(" ")


def scenario(outdir):
    disp = lambda page, lab, val, unit="", flags=0, widget=0, pos=0, mode=0: sx(
        m.T_DISPLAY_UPDATE, m.DisplayUpdate(page, lab, val, unit, flags, widget, pos, mode).encode())
    return "\n".join([
        f"sysex_log out:sx.log",
        "wait 300",
        sx(m.T_HELLO_ACK, m.HelloAck(5).encode()),
        sx(m.T_GET_CAPS),
        "wait 100",
        "tap ENV",
        "turn K1 2",
        "wait 50",
        disp(0, "AMPCD BRT", "65", "%"),
        disp(1, "INST LIGHT", "40"),
        disp(2, "ECS MODE", "AUTO"),
        disp(3, "CABIN TEMP", "----", "", 1),
        disp(4, "GONE", "1", "", 2),
        "wait 100",
        "shot screen.png",
        sx(m.T_PING, m.encode_nonce(0xCAFE)),
        "wait 50",
        # big views: knob (focus page 0), then the knob moves, then a toggle button, then a click button
        disp(0, "AMPCD BRT", "50", "%", 0, m.W_KNOB, 128, 0),
        sx(m.T_FOCUS, bytes([0])),
        "wait 600",
        "shot big_knob_50.png",
        disp(0, "AMPCD BRT", "90", "%", 0, m.W_KNOB, 230, 0),
        "wait 40",
        "shot big_knob_moving.png",
        "wait 600",
        "shot big_knob_90.png",
        disp(1, "MASTER ARM", "ON", "", 0, m.W_BUTTON, 1, m.MODE_TOGGLE),
        sx(m.T_FOCUS, bytes([1])),
        "wait 300",
        "shot big_toggle_on.png",
        disp(1, "MASTER ARM", "OFF", "", 0, m.W_BUTTON, 0, m.MODE_TOGGLE),
        "wait 200",
        "shot big_toggle_off.png",
        disp(2, "WEAPON REL", "READY", "", 0, m.W_BUTTON, 1, m.MODE_CLICK),
        sx(m.T_FOCUS, bytes([2])),
        "wait 200",
        "shot big_click_pressed.png",
        "wait 3500",
        "shot back_to_list.png",
        sx(m.T_PING, m.encode_nonce(0xCAFE + 1)),
        "wait 3500",
        "shot nomapper.png",
    ]) + "\n"


@unittest.skipUnless(os.path.isfile(EXE), "fm1-base host simulator not built")
class FirmwareInSimulator(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.out = tempfile.mkdtemp()
        script = os.path.join(cls.out, "dcs.txt")
        with open(script, "w") as f:
            f.write(scenario(cls.out))
        cls.proc = subprocess.run([EXE, script, cls.out], capture_output=True, text=True,
                                 timeout=120)
        with open(os.path.join(cls.out, "sx.log"), "rb") as f:
            cls.raw = f.read()

    def frames(self):
        ps = p.FrameParser()
        return list(ps.feed(self.raw)), ps

    def test_simulator_ran_clean(self):
        self.assertEqual(self.proc.returncode, 0, self.proc.stdout[-800:] + self.proc.stderr[-500:])
        self.assertNotIn("FAIL", self.proc.stdout)

    def test_stream_is_valid_and_python_mapper_accepts_it(self):
        frs, ps = self.frames()
        self.assertEqual((ps.crc_errors, ps.bad_frames), (0, 0))
        evs = []
        link = DeviceLink(lambda b: None, lambda d, e: evs.append(e))
        link.feed(self.raw)
        self.assertIsNotNone(link.hello)
        self.assertEqual(link.hello.input_count, 49)
        self.assertEqual(link.hello.proto_major, 1)
        self.assertEqual(len(link.caps.inputs), 49)
        # tap ENV -> id 3 press/release; K1 +2 -> id 23
        sig = [(e.input_id, e.kind, e.value) for e in evs]
        self.assertIn((3, m.KIND_BUTTON, 1), sig)
        self.assertIn((3, m.KIND_BUTTON, 0), sig)
        self.assertIn((23, m.KIND_ENCODER, 1), sig)
        self.assertEqual(link.lost_events, 0)

    def test_ping_answered(self):
        pongs = [pl for t, pl in self.frames()[0] if t == m.T_PONG]
        self.assertEqual([m.decode_nonce(x) for x in pongs], [0xCAFE, 0xCAFF])

    def test_screenshots_written(self):
        for n in ("screen.png", "nomapper.png", "big_knob_50.png", "big_toggle_on.png"):
            self.assertGreater(os.path.getsize(os.path.join(self.out, n)), 500)


if __name__ == "__main__":
    unittest.main()
