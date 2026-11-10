import os
import unittest

from dcsfm1 import protocol as p


class CodecTests(unittest.TestCase):
    def test_crc8_check_value(self):
        self.assertEqual(p.crc8(b"123456789"), 0xF4)  # CRC-8/SMBUS

    def test_pack_roundtrip_all_lengths(self):
        for n in range(0, 40):
            raw = bytes((i * 37 + 200) & 0xFF for i in range(n))
            packed = p.pack7(raw)
            self.assertTrue(all(b < 0x80 for b in packed))
            self.assertEqual(len(packed), p.packed_len(n))
            self.assertEqual(p.unpack7(packed), raw)

    def test_frame_is_7bit_clean_and_roundtrips(self):
        payload = bytes(range(256)) + bytes([0xFF] * 100)
        f = p.encode(0x01, payload)
        self.assertTrue(all(b < 0x80 for b in f[1:-1]))
        self.assertEqual(f[0], 0xF0)
        self.assertEqual(f[-1], 0xF7)
        self.assertEqual(p.decode(f), (0x01, payload))

    def test_spec_examples(self):
        enc = bytes([0x03, 0x01, 0x01, 0x0C, 0x04])
        self.assertEqual(p.decode(p.encode(0x10, enc)), (0x10, enc))
        disp = bytes.fromhex("0000 0A") + b"INST LIGHT" + b"\x0265\x01%"
        self.assertEqual(len(disp), 18)
        self.assertEqual(p.decode(p.encode(0x20, disp)), (0x20, disp))

    def test_empty_and_max(self):
        self.assertEqual(p.decode(p.encode(0x03)), (0x03, b""))
        big = os.urandom(p.MAX_PAYLOAD)
        self.assertEqual(p.decode(p.encode(0x21, big)), (0x21, big))
        with self.assertRaises(p.FrameError):
            p.encode(0x21, big + b"x")

    def test_corruption_detected(self):
        f = bytearray(p.encode(0x10, b"\x03\x01\x01\x0C\x04"))
        f[9] ^= 0x01
        with self.assertRaises(p.FrameError):
            p.decode(bytes(f))

    def test_high_bit_rejected(self):
        f = bytearray(p.encode(0x10, b"abc"))
        f[9] |= 0x80
        with self.assertRaises(p.FrameError):
            p.decode(bytes(f))

    def test_parser_resyncs_and_counts(self):
        good = p.encode(0x30, b"\x01\x02\x03\x04\x05\x06")
        bad = bytearray(good)
        bad[10] ^= 0x01
        ps = p.FrameParser()
        out = list(ps.feed(b"\x11\x22" + bytes(bad) + good[:6] + good))
        self.assertEqual(out, [(0x30, b"\x01\x02\x03\x04\x05\x06")])
        self.assertEqual(ps.crc_errors, 1)
        self.assertEqual(ps.bad_frames, 1)

    def test_parser_byte_at_a_time(self):
        f = p.encode(0x50, b"\xDE\xAD\xBE\xEF")
        ps = p.FrameParser()
        out = []
        for b in f:
            out += list(ps.feed(bytes([b])))
        self.assertEqual(out, [(0x50, b"\xDE\xAD\xBE\xEF")])


if __name__ == "__main__":
    unittest.main()
