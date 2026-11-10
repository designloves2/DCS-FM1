import unittest

from dcsfm1 import messages as m
from dcsfm1 import protocol as p
from dcsfm1.device import DeviceLink, DeviceManager, VirtualFM1


def pair(uid=b"\x01" * 8, events=None, jedec=0x856014):
    ev = events if events is not None else []
    box = {}
    link = DeviceLink(lambda b: box["dev"].feed(b), lambda d, e: ev.append(e))
    dev = VirtualFM1(lambda b: link.feed(b), uid, jedec)
    box["dev"] = dev
    return link, dev, ev


class MessageTests(unittest.TestCase):
    def test_spec_examples_match(self):
        self.assertEqual(m.InputEvent(3, 1, 1, 0x040C).encode(), bytes([3, 1, 1, 0x0C, 4]))
        d = m.DisplayUpdate(0, "INST LIGHT", "65", "%")
        self.assertEqual(d.encode(), bytes.fromhex("00 00 0A") + b"INST LIGHT\x0265\x01%")
        self.assertEqual(m.DisplayUpdate.decode(d.encode()), d)

    def test_roundtrips_and_truncation(self):
        h = m.Hello(1, 0, 0, 1, 1, 0, 22, 1, bytes(range(8)))
        self.assertEqual(m.Hello.decode(h.encode()), h)
        c = m.Capabilities([(1, 0), (20, 1)])
        self.assertEqual(m.Capabilities.decode(c.encode()), c)
        self.assertEqual(m.InputEvent.decode(m.InputEvent(20, 1, -3, 7).encode()).value, -3)
        u = m.DisplayUpdate(1, "A VERY LONG LABEL INDEED", "123456789012")
        dec = m.DisplayUpdate.decode(u.encode())
        self.assertEqual((len(dec.label), len(dec.value)), (16, 8))
        with self.assertRaises(m.MessageError):
            m.DisplayUpdate.decode(b"\x00\x00\x05AB")


class SessionTests(unittest.TestCase):
    def test_handshake_caps_input_display(self):
        link, dev, ev = pair()
        dev.boot()
        self.assertEqual(link.uid, "01" * 8)
        self.assertEqual(dev.session_id, 1)
        self.assertEqual(len(link.caps.inputs), 22)
        dev.press(3)
        dev.turn(20, -2)
        self.assertEqual([(e.input_id, e.value) for e in ev], [(3, 1), (20, -2)])
        link.show(m.DisplayUpdate(0, "ECS", "AUTO"))
        self.assertEqual(dev.display[0].value, "AUTO")

    def test_event_loss_detected_with_wraparound(self):
        link, dev, ev = pair()
        dev.boot()
        dev.seq = 0xFFFE
        dev.press(1)
        dev.drop_next_events = 2
        dev.release(1)
        dev.press(1)
        dev.release(1)
        self.assertEqual(link.lost_events, 2)

    def test_events_before_hello_ignored(self):
        link, dev, ev = pair()
        dev.press(1)
        self.assertEqual(ev, [])

    def test_incompatible_protocol_rejected(self):
        link, dev, _ = pair()
        link.feed(p.encode(m.T_HELLO, m.Hello(9, 0, 0, 1, 1, 0, 1, 1, b"\1" * 8).encode()))
        self.assertIsNone(link.hello)

    def test_corrupt_frames_ignored(self):
        link, dev, ev = pair()
        dev.boot()
        bad = bytearray(p.encode(m.T_INPUT_EVENT, m.InputEvent(1, 0, 1, 5).encode()))
        bad[9] ^= 1
        link.feed(bytes(bad))
        self.assertEqual(ev, [])
        self.assertEqual(link.parser.crc_errors, 1)

    def test_heartbeat_ping_goodbye(self):
        link, dev, _ = pair()
        dev.boot()
        dev.heartbeat(1234)
        self.assertEqual(link.last_heartbeat.uptime_ms, 1234)
        link.send(m.T_PING, m.encode_nonce(7))  # device replies PONG, ignored by link
        link.feed(p.encode(m.T_GOODBYE, b"\0"))
        self.assertTrue(link.closed)


class TwoDeviceTests(unittest.TestCase):
    """Same port name for both; identity by flash_uid; swap detection."""

    def build(self, uids, jedecs):
        mgr = DeviceManager()
        ev = []
        devs, links = [], []
        for idx, (u, j) in enumerate(zip(uids, jedecs)):
            box = {}
            lk = mgr.add_port(idx, lambda b, box=box: box["d"].feed(b),
                              lambda d, e, idx=idx: ev.append((d.uid, e)))
            d = VirtualFM1(lambda b, lk=lk: lk.feed(b), u, j)
            box["d"] = d
            devs.append(d)
            links.append(lk)
        return mgr, devs, links, ev

    def test_mixed_revisions_independent(self):
        a, b = b"\xAA" * 8, b"\xBB" * 8
        mgr, devs, links, ev = self.build([a, b], [0x856014, 0xB36014])
        for d in devs:
            d.boot()
        devs[0].press(1)
        devs[1].press(2)
        self.assertEqual([(u, e.input_id) for u, e in ev],
                         [(a.hex(), 1), (b.hex(), 2)])
        self.assertNotEqual(links[0].session_id, links[1].session_id)

    def test_swap_detected_on_reenumeration(self):
        a, b = b"\xAA" * 8, b"\xBB" * 8
        mgr, devs, links, _ = self.build([a, b], [0x856014, 0x856014])
        for d in devs:
            d.boot()
        self.assertEqual(mgr.swap_events, [])
        # replug: port 0 now hosts device B and vice versa
        mgr2 = mgr
        for lk in links:
            lk.hello = None
        links[0].feed(p.encode(m.T_HELLO, m.Hello(1, 0, 0, 1, 1, 0, 22, 1, b).encode()))
        self.assertEqual(mgr2.swap_events, [b.hex()])


if __name__ == "__main__":
    unittest.main()
