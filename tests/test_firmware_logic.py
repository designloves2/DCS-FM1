"""Cross-implementation test: firmware/dcs_fm1/app.c (stubbed platform, MSVC host build)
against the Python Mapper side. Skipped when MSVC is not installed.

This proves the firmware's protocol logic and its agreement with the Mapper. It does NOT prove
that app.c builds against the real fm1-base platform or runs on an FM-1.
"""
import os
import subprocess
import unittest

from dcsfm1 import messages as m
from dcsfm1 import protocol as p
from dcsfm1.device import DeviceLink, VirtualFM1

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
TESTDIR = os.path.join(ROOT, "firmware", "dcs_fm1", "test")
EXE = os.path.join(TESTDIR, "out", "test_app.exe")
BAT = os.path.join(TESTDIR, "build_app_test.bat")
VCVARS = r"C:\Program Files\Microsoft Visual Studio\18\Community\VC\Auxiliary\Build\vcvars64.bat"


def run_scenario():
    if not os.path.isfile(EXE) and os.path.isfile(VCVARS) and os.path.isfile(BAT):
        subprocess.run(["cmd.exe", "/c", BAT], check=True, capture_output=True)
    if not os.path.isfile(EXE):
        return None
    out = subprocess.run([EXE], capture_output=True, text=True, check=True).stdout
    sections, cur = {}, None
    for line in out.splitlines():
        if line.startswith("## "):
            cur = line[3:]
            sections[cur] = []
        elif cur:
            sections[cur].append(line)
    return sections


def frames(lines):
    return [bytes.fromhex(l[3:]) for l in lines if l.startswith("TX ")]


def texts(lines):
    return [l[5:] for l in lines if l.startswith("TEXT ")]


@unittest.skipUnless(os.path.isfile(EXE) or os.path.isfile(VCVARS), "MSVC not available")
class FirmwareLogic(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.s = run_scenario()

    def decode(self, fr):
        t, pl = p.decode(fr)
        return t, pl

    def test_hello_uid_fold_and_versions(self):
        (fr,) = frames(self.s["hello"])
        t, pl = self.decode(fr)
        self.assertEqual(t, m.T_HELLO)
        h = m.Hello.decode(pl)
        fold = bytearray(8)
        for i in range(16):
            fold[i & 7] ^= i + 1
        self.assertEqual((h.proto_major, h.proto_minor, h.input_count), (1, 0, 49))
        self.assertEqual(h.flash_uid, bytes(fold))

    def test_caps_match_virtual_device_input_map(self):
        (fr,) = frames(self.s["ack+caps"])
        t, pl = self.decode(fr)
        self.assertEqual(t, m.T_CAPS)
        caps = m.Capabilities.decode(pl)
        self.assertEqual(sorted(caps.inputs), sorted(VirtualFM1.INPUTS))
        self.assertEqual((caps.width, caps.height), (240, 240))

    def test_events(self):
        got = []
        for sec in ("button", "long", "encoder+pot", "keys"):
            for fr in frames(self.s[sec]):
                t, pl = self.decode(fr)
                if t == m.T_INPUT_EVENT:
                    e = m.InputEvent.decode(pl)
                    got.append((e.input_id, e.kind, e.value, e.sequence))
        self.assertEqual([g[:3] for g in got], [
            (3, 0, 1), (3, 0, 0), (12, 0, 1), (12, 0, 2), (12, 0, 0),
            (23, 1, 2), (23, 1, -1), (30, 2, 127), (30, 2, 124), (37, 0, 1), (37, 0, 0)])
        seqs = [g[3] for g in got]
        self.assertEqual(seqs, list(range(seqs[0], seqs[0] + len(seqs))))   # no gaps

    def test_display_uppercased_and_link_states(self):
        d = texts(self.s["display"])
        self.assertIn("INST LIGHT", d)
        self.assertIn("65", d)
        self.assertIn("LINK", texts(self.s["ack+caps"]))
        self.assertIn("NO MAPPER", texts(self.s["timeout"]))

    def test_ping_is_echoed_and_bad_frames_ignored(self):
        (fr,) = frames(self.s["ping"])
        t, pl = self.decode(fr)
        self.assertEqual((t, m.decode_nonce(pl)), (m.T_PONG, 0x06070809))
        self.assertIn("ret 1", self.s["corrupt"])        # ours but damaged: consumed, ignored
        self.assertIn("foreign 0", self.s["corrupt"])    # not ours: left to the platform

    def test_backlog_overflow_counted_and_order_kept(self):
        self.assertIn("overflow 6", self.s["backlog"])
        ev = [m.InputEvent.decode(p.decode(f)[1]) for f in frames(self.s["backlog"])
              if p.decode(f)[0] == m.T_INPUT_EVENT]
        self.assertEqual(len(ev), 64)
        seqs = [e.sequence for e in ev]
        self.assertEqual(seqs, list(range(seqs[0], seqs[0] + 64)))

    def test_python_mapper_accepts_the_whole_firmware_stream(self):
        """Feed every frame the firmware emitted, in order, to the real DeviceLink."""
        sent, evs = [], []
        link = DeviceLink(lambda b: sent.append(b), lambda d, e: evs.append(e))
        order = ["hello", "ack+caps", "button", "long", "encoder+pot", "keys", "ping"]
        for sec in order:
            for fr in frames(self.s[sec]):
                link.feed(fr)
        self.assertIsNotNone(link.hello)
        self.assertEqual(len(link.caps.inputs), 49)
        self.assertEqual(len(evs), 11)
        self.assertEqual(link.lost_events, 0)
        self.assertEqual(link.parser.crc_errors + link.parser.bad_frames, 0)
        self.assertTrue(sent)                             # HELLO_ACK + GET_CAPS went back


if __name__ == "__main__":
    unittest.main()
