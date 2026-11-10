"""Demo: the Mapper talking to a virtual FM-1 and a fake DCS-BIOS, all in this one process.

    python demo.py            opens two windows: the Mapper and the virtual FM-1
    python demo.py --shots D  (no windows) writes screenshots into folder D

Nothing here touches real hardware or DCS. The fake DCS-BIOS answers commands the Mapper sends
(INC/DEC knob, TOGGLE switch) by changing its state and broadcasting it back.
"""
import os
import socket
import struct
import sys

from PyQt6.QtCore import QTimer, Qt
from PyQt6.QtWidgets import (QApplication, QGridLayout, QLabel, QPushButton, QSlider,
                             QVBoxLayout, QWidget)

from dcsfm1 import messages as m
from dcsfm1.controller import AppController
from dcsfm1.dcsbios.catalog import Control
from dcsfm1.dcsbios.export import SYNC
from dcsfm1.device import VirtualFM1
from dcsfm1.gui.main_window import MainWindow, apply_dark
from dcsfm1.mapping import Action, Mapping

UID = bytes.fromhex("a1b2c3d4e5f60718")
KNOB = "AMPCD_BRT_CTL"          # real F/A-18C control (knob: variable_step, has an output)


class FakeDcsBios:
    """Listens for commands (UDP), keeps a tiny state, broadcasts it as an export stream."""

    def __init__(self, catalog, export_port):
        self.cat = catalog
        self.rx = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.rx.bind(("127.0.0.1", 0))
        self.rx.setblocking(False)
        self.port = self.rx.getsockname()[1]
        self.tx = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.export_port = export_port
        self.words = {}                      # address -> 16-bit word
        self.last = ""
        for c in catalog.controls.values():  # start every known output at 0
            for o in c.outputs:
                if o.type == "integer":
                    self.words.setdefault(o.address, 0)
        self.words[catalog.controls[KNOB].outputs[0].address] = 32768

    def _out(self, c):
        return next(o for o in c.outputs if o.type == "integer")

    def poll(self):
        while True:
            try:
                data, _ = self.rx.recvfrom(256)
            except BlockingIOError:
                break
            line = data.decode("ascii", "replace").strip()
            self.last = line
            try:
                ident, arg = line.split(" ", 1)
            except ValueError:
                continue
            c = self.cat.controls.get(ident)
            if not c or not c.outputs:
                continue
            o = self._out(c)
            cur = (self.words[o.address] & o.mask) >> o.shift_by
            if arg.startswith(("+", "-")):
                new = max(0, min(o.max_value, cur + int(arg)))
            elif arg == "TOGGLE":
                new = 0 if cur else min(1, o.max_value)
            elif arg in ("INC", "DEC"):
                new = max(0, min(o.max_value, cur + (1 if arg == "INC" else -1)))
            elif arg.isdigit():
                new = min(int(arg), o.max_value)
            else:
                continue
            self.words[o.address] = (self.words[o.address] & ~o.mask) | ((new << o.shift_by) & o.mask)

    def broadcast(self):
        out = bytearray(SYNC)
        for a, w in self.words.items():
            out += struct.pack("<HH", a, 2) + struct.pack("<H", w)
        for i in range(0, len(out), 1200):
            self.tx.sendto(bytes(out[i:i + 1200]), ("127.0.0.1", self.export_port))


class VirtualPanel(QWidget):
    """What the FM-1 would show, plus clickable buttons / knob / pot."""

    def __init__(self, dev, uid_hex):
        super().__init__()
        self.dev = dev
        self.setWindowTitle("Virtual FM-1")
        v = QVBoxLayout(self)
        self.head = QLabel("DCS-FM1")
        self.head.setStyleSheet("font: bold 16px; color: white;")
        v.addWidget(self.head)
        self.rows = []
        for _ in range(8):
            l = QLabel(" ")
            l.setMinimumWidth(300)
            l.setStyleSheet("font: 15px 'Consolas'; color: #ffb84a; background:#000; padding:2px;")
            self.rows.append(l)
            v.addWidget(l)
        g = QGridLayout()
        v.addLayout(g)
        for i in range(4):                               # buttons 1..4
            b = QPushButton(f"Button {i + 1}")
            b.pressed.connect(lambda i=i: dev.press(i + 1))
            b.released.connect(lambda i=i: dev.release(i + 1))
            g.addWidget(b, 0, i)
        ccw, cw = QPushButton("Knob 1  turn left"), QPushButton("Knob 1  turn right")
        ccw.clicked.connect(lambda: dev.turn(20, -1))
        cw.clicked.connect(lambda: dev.turn(20, 1))
        g.addWidget(ccw, 1, 0, 1, 2)
        g.addWidget(cw, 1, 2, 1, 2)
        self.pot = QSlider(Qt.Orientation.Horizontal)
        self.pot.setRange(0, 127)
        self.pot.valueChanged.connect(lambda x: dev._event(30, m.KIND_POT, x))
        g.addWidget(QLabel("MASTER"), 2, 0)
        g.addWidget(self.pot, 2, 1, 1, 3)
        self.t = QTimer(self)
        self.t.timeout.connect(self.refresh)
        self.t.start(100)

    def refresh(self):
        linked = self.dev.session_id is not None
        self.head.setText("DCS-FM1     " + ("LINK" if linked else "WAITING"))
        for r in range(8):
            u = self.dev.display.get(r)
            if not u or u.flags & 2:
                self.rows[r].setText(" ")
                continue
            self.rows[r].setText(f"{u.label.upper():<16}{(u.value.upper() + ' ' + u.unit):>12}")
            self.rows[r].setStyleSheet(
                "font: 15px 'Consolas'; background:#000; padding:2px; color: "
                + ("#555" if u.flags & 1 else "#ffb84a"))


def toggle_control(cat):
    for c in cat.controls.values():
        if (c.outputs and c.outputs[0].type == "integer" and c.outputs[0].max_value == 1
                and any(i.interface == "action" and i.argument == "TOGGLE" for i in c.inputs)):
            return c.identifier
    return None


def build(ctl_ports=None):
    ctl_holder = {}
    probe = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    probe.bind(("127.0.0.1", 0))
    export_port = probe.getsockname()[1]
    probe.close()
    tmp_cat = AppController(multicast=False, export_port=export_port)  # loads catalog
    tmp_cat.shutdown()
    bios = FakeDcsBios(tmp_cat.catalog, export_port)
    ctl = AppController(multicast=False, cmd_port=bios.port, export_port=export_port)
    ctl.start_dcsbios()

    box = {}
    link = ctl.add_link(lambda b: box["dev"].feed(b))
    dev = VirtualFM1(lambda b: link.feed(b), UID)
    box["dev"] = dev
    dev.boot()

    # a ready-made profile: knob -> display brightness, button 1 -> a real toggle switch, button 2 -> same
    uid = UID.hex()
    ctl.assign(uid, "encoder", 20, KNOB)
    ctl.device_profile(uid).mappings[-1].display.label = "AMPCD BRT"
    sw = toggle_control(ctl.catalog)
    if sw:
        ctl.assign(uid, "button", 1, sw)
        ctl.device_profile(uid).mappings[-1].display.label = sw[:16]
    ctl.runtime.engine.allow_before_sync = False
    return ctl, bios, dev, link


def main():
    shots = None
    if "--shots" in sys.argv:
        shots = sys.argv[sys.argv.index("--shots") + 1]
    app = QApplication(sys.argv)
    apply_dark(app)
    ctl, bios, dev, link = build()
    win = MainWindow(ctl)
    panel = VirtualPanel(dev, UID.hex())
    win.show()
    panel.show()
    panel.move(win.x() + win.width() + 10, win.y())

    def bios_step():
        bios.poll()
        bios.broadcast()
    t = QTimer()
    t.timeout.connect(bios_step)
    t.start(33)
    QTimer.singleShot(400, lambda: (ctl.run(), win.refresh_all()))

    if shots:
        os.makedirs(shots, exist_ok=True)
        steps = []

        def pump(ms):
            from PyQt6.QtCore import QEventLoop
            loop = QEventLoop()
            QTimer.singleShot(ms, loop.quit)
            loop.exec()

        pump(1200)
        win.dev_list.setCurrentRow(0)
        win.refresh_table()
        pump(300)
        win.grab().save(os.path.join(shots, "1_mapper_start.png"))
        panel.grab().save(os.path.join(shots, "1_fm1_start.png"))
        for _ in range(3):                                  # turn the knob right 3 clicks
            dev.turn(20, 1)
            pump(120)
        dev.press(1); pump(100); dev.release(1); pump(400)  # press button 1 (toggle)
        pump(400)
        win.grab().save(os.path.join(shots, "2_mapper_after.png"))
        panel.grab().save(os.path.join(shots, "2_fm1_after.png"))
        print("last command seen by fake DCS-BIOS:", bios.last)
        print("commands sent by Mapper:", ctl.runtime.engine.sent)
        ctl.shutdown()
        return 0
    rc = app.exec()
    ctl.shutdown()
    return rc


if __name__ == "__main__":
    sys.exit(main())
