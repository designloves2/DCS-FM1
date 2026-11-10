import socket
import struct
import time
import unittest

from dcsfm1.dcsbios.catalog import Control, InputSpec, OutputSpec
from dcsfm1.dcsbios.export import SYNC, ExportDecoder
from dcsfm1.dcsbios.transport import (CommandError, CommandSender,
                                      ExportReceiver, build_command)

CTRL = Control("KNOB", "Cat", "limited_dial", "d", inputs=[
    InputSpec("set_state", max_value=65535),
    InputSpec("variable_step", max_value=65535, suggested_step=3200),
    InputSpec("action", argument="TOGGLE"),
])


class BuildTests(unittest.TestCase):
    def test_commands(self):
        self.assertEqual(build_command(CTRL, "set_state", 100), b"KNOB 100\n")
        self.assertEqual(build_command(CTRL, "variable_step", -3200), b"KNOB -3200\n")
        self.assertEqual(build_command(CTRL, "variable_step", 3200), b"KNOB +3200\n")
        self.assertEqual(build_command(CTRL, "action", "TOGGLE"), b"KNOB TOGGLE\n")

    def test_rejections(self):
        for iface, arg in [("set_state", 65536), ("set_state", -1),
                           ("variable_step", 70000), ("fixed_step", 1), ("action", "OTHER"),
                           ("set_state", "1\nX 2")]:
            with self.assertRaises(CommandError):
                build_command(CTRL, iface, arg)


class UdpTests(unittest.TestCase):
    def test_sender_reaches_listener(self):
        rx = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        rx.bind(("127.0.0.1", 0))
        rx.settimeout(2)
        s = CommandSender(port=rx.getsockname()[1])
        self.assertTrue(s.send(b"KNOB 5\n"))
        self.assertEqual(rx.recvfrom(100)[0], b"KNOB 5\n")
        s.close()
        self.assertFalse(s.send(b"x"))
        self.assertEqual(s.failed, 1)
        rx.close()

    def test_receiver_decodes_stream(self):
        dec = ExportDecoder()
        r = ExportReceiver(dec, host="127.0.0.1", port=0, group=None)
        r.start()
        try:
            tx = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
            tx.sendto(SYNC + struct.pack("<HH", 0x40, 2) + b"\x34\x12",
                      ("127.0.0.1", r.bound_port))
            out = OutputSpec(0x40, 0xFFFF, 0, 65535, "integer")
            for _ in range(50):
                with r.lock:
                    if dec.frames:
                        break
                time.sleep(0.02)
            with r.lock:
                self.assertEqual(dec.read_int(out), 0x1234)
            tx.close()
        finally:
            r.stop()
        self.assertIsNone(r._thread)


if __name__ == "__main__":
    unittest.main()
