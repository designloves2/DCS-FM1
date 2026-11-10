import os
import struct
import unittest

from dcsfm1.dcsbios import catalog
from dcsfm1.dcsbios.catalog import OutputSpec
from dcsfm1.dcsbios.export import SYNC, ExportDecoder, StateCache


def write(addr: int, data: bytes) -> bytes:
    return struct.pack("<HH", addr, len(data)) + data


class DecoderTests(unittest.TestCase):
    def test_example_from_developer_guide(self):
        d = ExportDecoder()
        d.feed(SYNC + bytes([0x00, 0x10, 0x04, 0x00, 0x41, 0x2D, 0x31, 0x30]))
        self.assertEqual(bytes(d.state[0x1000:0x1004]), b"A-10")

    def test_integer_mask_shift(self):
        d = ExportDecoder()
        d.feed(SYNC + write(0x2000, struct.pack("<H", 0b1011_0000)))
        out = OutputSpec(0x2000, 0b0011_0000, 4, 3, "integer")
        self.assertEqual(d.read_int(out), 3)

    def test_chunked_feed_and_garbage_before_sync(self):
        d = ExportDecoder()
        stream = b"\x01\x02\x03" + SYNC + write(0x10, b"\xAA\xBB")
        for i in range(len(stream)):
            d.feed(stream[i:i + 1])
        self.assertEqual(bytes(d.state[0x10:0x12]), b"\xAA\xBB")
        self.assertEqual(d.dropped_bytes, 3)

    def test_resync_after_gap(self):
        d = ExportDecoder()
        d.feed(SYNC + write(0, b"\x01\x02") [:5])  # truncated write
        d.reset()
        d.feed(SYNC + write(0x20, b"\x07\x00"))
        self.assertEqual(d.state[0x20], 7)

    def test_string(self):
        d = ExportDecoder()
        d.feed(SYNC + write(0x100, b"F/A-18C\x00\x00"[:8]))
        out = OutputSpec(0x100, 0, 0, 0, "string", max_length=8)
        self.assertEqual(d.read_string(out), "F/A-18C")

    def test_stale_until_first_frame(self):
        d = ExportDecoder()
        c = StateCache(d, stale_after_s=1.0)
        out = OutputSpec(0, 0xFFFF, 0, 65535, "integer")
        self.assertIsNone(c.get(out))
        d.feed(SYNC)
        self.assertEqual(c.get(out), 0)
        self.assertIsNone(c.get(out, now=d.last_frame_time + 5))

    def test_out_of_range_write_dropped(self):
        d = ExportDecoder()
        d.feed(SYNC + write(0xFFFE, b"\x01\x02\x03\x04"))
        self.assertEqual(d.dropped_bytes, 4)


class CatalogTests(unittest.TestCase):
    def test_missing_dir_is_not_an_error(self):
        self.assertEqual(catalog.list_modules(r"Z:\nope"), [])
        c = catalog.load_module("X", r"Z:\nope")
        self.assertEqual(c.controls, {})
        self.assertTrue(c.errors)

    @unittest.skipUnless(
        os.path.isfile(os.path.join(catalog.json_dir(), "FA-18C_hornet.json")),
        "DCS-BIOS not installed")
    def test_real_hornet(self):
        c = catalog.load_module("FA-18C_hornet")
        self.assertFalse(c.errors, c.errors[:3])
        self.assertGreater(len(c.controls), 400)
        amp = c.controls["AMPCD_BRT_CTL"]
        self.assertTrue(amp.has_input and amp.has_output)
        self.assertEqual(amp.outputs[0].address, 29920)


if __name__ == "__main__":
    unittest.main()
