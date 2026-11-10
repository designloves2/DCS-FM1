"""End-to-end: VirtualFM1 -> link -> engine -> UDP -> fake DCS-BIOS -> export -> display."""
import socket
import struct
import time
import unittest

from dcsfm1.dcsbios.catalog import Catalog, Control, InputSpec, OutputSpec
from dcsfm1.dcsbios.export import SYNC, ExportDecoder
from dcsfm1.dcsbios.transport import CommandSender, ExportReceiver
from dcsfm1.device import VirtualFM1
from dcsfm1.mapping import Action, DeviceProfile, DisplayCfg, Mapping, Profile
from dcsfm1.runtime import Runtime

UID = b"\x11" * 8
OUT = OutputSpec(0x100, 0xFFFF, 0, 65535, "integer")


class FakeDcsBios:
    """Receives commands on UDP, emits export frames to the Mapper."""

    def __init__(self, export_port: int):
        self.rx = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.rx.bind(("127.0.0.1", 0))
        self.rx.settimeout(2)
        self.port = self.rx.getsockname()[1]
        self.tx = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.export_port = export_port

    def set_value(self, v: int):
        self.tx.sendto(SYNC + struct.pack("<HH", 0x100, 2) + struct.pack("<H", v),
                       ("127.0.0.1", self.export_port))

    def command(self) -> bytes:
        return self.rx.recvfrom(100)[0]

    def close(self):
        self.rx.close()
        self.tx.close()


def wait(cond, t=2.0):
    end = time.time() + t
    while time.time() < end:
        if cond():
            return True
        time.sleep(0.01)
    return False


class RuntimeE2E(unittest.TestCase):
    def setUp(self):
        cat = Catalog("T")
        cat.controls["KNOB"] = Control("KNOB", "C", "dial", "Brightness", [
            InputSpec("variable_step", max_value=65535, suggested_step=3200)], [OUT])
        prof = Profile("T", devices=[DeviceProfile(UID.hex(), "A", [
            Mapping("m", "encoder", 20, "KNOB", Action("INC"), Action("DEC"),
                    display=DisplayCfg(label="BRT", unit="%", widget="text"))])])
        self.dec = ExportDecoder()
        self.rcv = ExportReceiver(self.dec, "127.0.0.1", 0, group=None)
        self.rcv.start()
        self.bios = FakeDcsBios(self.rcv.bound_port)
        self.sender = CommandSender(port=self.bios.port)
        self.rt = Runtime(prof, cat, self.sender, self.dec, self.rcv, stale_after_s=0.3)
        box = {}
        self.link = self.rt.add_port(0, lambda b: box["dev"].feed(b))
        self.dev = VirtualFM1(lambda b: self.link.feed(b), UID)
        box["dev"] = self.dev
        self.dev.boot()

    def tearDown(self):
        self.rcv.stop()
        self.sender.close()
        self.bios.close()

    def test_full_roundtrip(self):
        self.assertEqual(self.rt.run(), [])
        # before DCS-BIOS sync: input is blocked
        self.dev.turn(20, 1)
        self.assertEqual(self.rt.engine.blocked, 1)
        self.bios.set_value(42)
        self.assertTrue(wait(lambda: self.dec.frames > 0))
        # input -> command reaches DCS-BIOS
        self.dev.turn(20, 1)
        self.assertEqual(self.bios.command(), b"KNOB +3200\n")
        self.dev.turn(20, -2)
        self.assertEqual(self.bios.command(), b"KNOB -6400\n")
        # state -> device display
        self.assertGreater(self.rt.tick(), 0)
        self.assertEqual((self.dev.display[0].label, self.dev.display[0].value), ("BRT", "42"))
        self.bios.set_value(43)
        self.assertTrue(wait(lambda: (self.rt.tick(), self.dev.display[0].value == "43")[1]))
        # stream goes quiet -> stale, never the old value
        self.assertTrue(wait(lambda: (self.rt.tick(), self.dev.display[0].value == "----")[1]))
        self.assertEqual(self.dev.display[0].flags, 1)

    def test_run_refused_when_device_missing_and_stop_blocks(self):
        self.link.closed = True
        self.assertTrue(self.rt.run())
        self.link.closed = False
        self.assertEqual(self.rt.run(), [])
        self.rt.stop()
        self.assertEqual(self.dev.display[0].label, "STOP")
        self.bios.set_value(1)
        wait(lambda: self.dec.frames > 0)
        self.dev.turn(20, 1)
        self.assertEqual(self.sender.sent, 0)


class ConnectionTests(unittest.TestCase):
    def build(self, n=1):
        self.t = [0.0]
        cat = Catalog("T")
        cat.controls["PB"] = Control("PB", "C", "pb", "push", [
            InputSpec("set_state", max_value=1)], [])
        prof = Profile("T", devices=[DeviceProfile(UID.hex(), "A", [
            Mapping("m", "button", 1, "PB", press=Action("PRESS"),
                    release=Action("RELEASE"), long_press=Action("SET", value=1),
                    display=DisplayCfg(enabled=False))])])
        self.sent = []
        outer = self

        class Sender:
            def send(self, b):
                outer.sent.append(b)
                return True

        self.rt = Runtime(prof, cat, Sender(), ExportDecoder(), clock=lambda: self.t[0],
                          link_timeout_s=3.0)
        self.rt.engine.allow_before_sync = True
        self.devs, self.links = [], []
        for i in range(n):
            box = {}
            lk = self.rt.add_port(i, lambda b, box=box: box["d"].feed(b))
            d = VirtualFM1(lambda b, lk=lk: lk.feed(b), UID)
            box["d"] = d
            d.boot()
            self.devs.append(d)
            self.links.append(lk)

    def test_timeout_offline_and_recovery(self):
        self.build()
        self.assertEqual(self.rt.run(), [])
        self.devs[0].press(1)
        self.assertEqual(self.sent, [b"PB 1\n"])
        self.t[0] = 5.0
        self.assertEqual(self.rt.check_connections(), ["A: offline (no signal)"])
        self.devs[0].press(1)               # a frame arrives: back online at once, input NOT lost
        self.assertEqual(self.sent[-1], b"PB 1\n")
        self.assertEqual(len(self.sent), 2)
        self.assertEqual(self.rt.check_connections(), [])
        self.devs[0].release(1)
        self.assertEqual(self.sent[-1], b"PB 0\n")

    def test_heartbeat_keeps_an_idle_device_online(self):
        self.build()
        self.assertEqual(self.rt.run(), [])
        for sec in range(1, 12):            # 11 idle seconds, device heartbeats every second
            self.t[0] = float(sec)
            self.devs[0].tick_heartbeat(self.t[0])
            self.assertEqual(self.rt.check_connections(), [], f"dropped at {sec}s")
        self.assertEqual(self.rt.devices.links[0].last_heartbeat.uptime_ms, 11000)

    def test_long_press(self):
        self.build()
        self.rt.run()
        self.devs[0]._event(1, 0, 2)
        self.assertEqual(self.sent, [b"PB 1\n"])

    def test_duplicate_uid_conflict_blocks_until_resolved(self):
        self.build(n=2)
        self.assertEqual(self.rt.run(), [])
        self.assertEqual(self.rt.check_connections(), ["A: offline (identity conflict)"])
        self.devs[0].press(1)
        self.devs[1].press(1)
        self.assertEqual(self.sent, [])
        self.assertEqual(self.rt.conflicts, {UID.hex()})
        self.links[1].closed = True         # one unplugged -> conflict resolved
        self.assertEqual(self.rt.check_connections(), ["A: back online"])


if __name__ == "__main__":
    unittest.main()
