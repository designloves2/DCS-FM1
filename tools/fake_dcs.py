"""Stand-in for DCS World + DCS-BIOS, for testing the real Mapper and FM-1 without the game.

Listens for commands on 127.0.0.1:7778, keeps the control values, and multicasts them as a DCS-BIOS export
stream (239.255.50.10:5010). Do not run it while DCS is running. Usage: python tools/fake_dcs.py [seconds]
"""
import os
import socket
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from demo import SYNC, FakeDcsBios  # noqa: E402
from dcsfm1.dcsbios.catalog import load_module  # noqa: E402

GROUP, EXPORT_PORT = "239.255.50.10", 5010


class Sim(FakeDcsBios):
    def __init__(self, catalog):
        super().__init__(catalog, EXPORT_PORT)
        self.rx.close()
        self.rx = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.rx.bind(("127.0.0.1", 7778))                      # fails if DCS-BIOS is already there
        self.rx.setblocking(False)
        self.tx.setsockopt(socket.IPPROTO_IP, socket.IP_MULTICAST_TTL, 0)   # never leaves this PC
        for c in catalog.controls.values():                    # dials start in the middle so both directions show
            for o in c.outputs:
                if o.type == "integer" and o.max_value > 1000:
                    self.words[o.address] = o.max_value // 2

    def broadcast(self):
        import struct
        items = list(self.words.items())
        for i in range(0, len(items), 150):
            out = bytearray(SYNC)
            for a, w in items[i:i + 150]:
                out += struct.pack("<HHH", a, 2, w)
            self.tx.sendto(bytes(out), (GROUP, EXPORT_PORT))


def main():
    sim = Sim(load_module("FA-18C_hornet" if os.environ.get("FA18_LONG") else "FA-18C"))
    end = time.time() + float(sys.argv[1] if len(sys.argv) > 1 else 3600)
    print("fake DCS running", flush=True)
    last, nxt = "", 0.0
    while time.time() < end:
        sim.poll()
        if sim.last != last:
            last = sim.last
            print("command:", last, flush=True)
            nxt = 0.0                                          # show the new value at once
        if time.time() >= nxt:
            sim.broadcast()
            nxt = time.time() + 0.033
        time.sleep(0.002)


if __name__ == "__main__":
    main()
