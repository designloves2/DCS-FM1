"""Controller + offscreen GUI smoke tests (no real MIDI hardware)."""
import os
import unittest

os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")

from dcsfm1 import messages as m
from dcsfm1.controller import AppController
from dcsfm1.dcsbios import catalog as cat
from dcsfm1.dcsbios.catalog import Control, InputSpec
from dcsfm1.device import VirtualFM1
from dcsfm1.mapping import default_actions

UID = b"\x21" * 8
HAS_BIOS = os.path.isfile(os.path.join(cat.json_dir(), "FA-18C_hornet.json"))


def attach(ctl):
    box = {}
    link = ctl.add_link(lambda b: box["dev"].feed(b))
    dev = VirtualFM1(lambda b: link.feed(b), UID)
    box["dev"] = dev
    dev.boot()
    return dev, link


class DefaultActionTests(unittest.TestCase):
    def test_suggestions(self):
        knob = Control("K", "c", "t", "", [InputSpec("variable_step", max_value=65535,
                                                       suggested_step=3200)])
        sw = Control("S", "c", "t", "", [InputSpec("action", argument="TOGGLE")])
        pb = Control("P", "c", "t", "", [InputSpec("set_state", max_value=1)])
        ro = Control("R", "c", "t", "", [])
        self.assertEqual(default_actions("encoder", knob)["clockwise"].action, "INC")
        self.assertEqual(default_actions("button", sw)["press"].action, "TOGGLE")
        self.assertEqual(set(default_actions("button", pb)), {"press", "release"})
        self.assertEqual(default_actions("encoder", ro), {})
        self.assertEqual(default_actions("button", knob), {})


@unittest.skipUnless(HAS_BIOS, "DCS-BIOS not installed")
class ControllerFlow(unittest.TestCase):
    def setUp(self):
        self.ctl = AppController(multicast=False)
        self.ctl.receiver._port = 0
        self.dev, self.link = attach(self.ctl)

    def tearDown(self):
        self.ctl.shutdown()

    def test_hello_registers_device_then_learn_assign_run(self):
        self.assertEqual([d[2] for d in self.ctl.devices()], ["online"])
        self.ctl.start_learn(UID.hex())
        self.dev.release(3)
        self.assertIsNone(self.ctl.pending_learn)        # release is ignored
        self.dev.turn(22, 1)
        self.assertEqual(self.ctl.pending_learn, (UID.hex(), "encoder", 22))
        ctrl = next(c for c in self.ctl.catalog.controls.values()
                    if any(i.interface == "variable_step" for i in c.inputs) and c.has_output)
        mp = self.ctl.assign(UID.hex(), "encoder", 22, ctrl.identifier)
        self.assertEqual(mp.clockwise.action, "INC")
        self.assertEqual(self.ctl.run(), [])
        self.ctl.stop()

    def test_reassign_same_input_replaces(self):
        ids = [c.identifier for c in self.ctl.catalog.controls.values()
               if any(i.interface == "variable_step" for i in c.inputs)][:2]
        self.ctl.assign(UID.hex(), "encoder", 20, ids[0])
        self.ctl.assign(UID.hex(), "encoder", 20, ids[1])
        d = self.ctl.device_profile(UID.hex())
        self.assertEqual([m.control_id for m in d.mappings], [ids[1]])

    def test_profile_save_load_roundtrip(self):
        import tempfile
        cid = next(iter(self.ctl.catalog.controls))
        self.ctl.assign(UID.hex(), "button", 1, cid)
        with tempfile.TemporaryDirectory() as t:
            p = os.path.join(t, "p.json")
            self.ctl.save_profile(p)
            self.ctl.device_profile(UID.hex()).mappings.clear()
            self.ctl.load_profile(p)
        self.assertEqual(len(self.ctl.device_profile(UID.hex()).mappings), 1)

    def test_window_builds_and_lists_controls(self):
        from PyQt6.QtWidgets import QApplication
        from dcsfm1.gui.main_window import MainWindow
        app = QApplication.instance() or QApplication([])
        w = MainWindow(self.ctl)
        w.refresh_all()
        self.assertGreater(w.ctl_list.count(), 400)
        self.assertEqual(w.dev_list.count(), 1)
        w.search.setText("AMPCD_BRT")
        self.assertGreaterEqual(w.ctl_list.count(), 1)
        w.dev_list.setCurrentRow(0)
        cid = "AMPCD_BRT_CTL"
        self.ctl.assign(UID.hex(), "encoder", 21, cid)
        w.refresh_table()
        self.assertEqual(w.table.rowCount(), 1)
        w.table.selectRow(0)
        w.cb["clockwise"].setCurrentText("DEC")
        mp = self.ctl.device_profile(UID.hex()).mappings[0]
        self.assertEqual(mp.clockwise.action, "DEC")
        w.t_poll.stop(); w.t_tick.stop(); w.t_slow.stop()


if __name__ == "__main__":
    unittest.main()


class VirtualPanelTests(unittest.TestCase):
    def test_mouse_makes_firmware_events(self):
        from PyQt6.QtCore import QPoint, Qt
        from PyQt6.QtTest import QTest
        from PyQt6.QtWidgets import QApplication
        from dcsfm1.device import DeviceLink
        from dcsfm1.gui.virtual_panel import VirtualPanel
        app = QApplication.instance() or QApplication([])
        evs = []
        box = {}
        link = DeviceLink(lambda b: box["dev"].feed(b), lambda d, e: evs.append((e.input_id, e.kind, e.value)))
        dev = VirtualFM1(lambda b: link.feed(b), UID)
        box["dev"] = dev
        dev.boot()
        w = VirtualPanel(dev)
        w.resize(870, 520)                       # scale 1: design coordinates = pixels
        w.show()
        QTest.mouseClick(w, Qt.MouseButton.LeftButton, pos=QPoint(499, 179))          # FX = button 1
        QTest.mouseClick(w, Qt.MouseButton.LeftButton, pos=QPoint(166, 83))           # a click alone: no turn
        self.assertEqual(evs, [(1, 0, 1), (1, 0, 0)])
        from PyQt6.QtCore import QEvent, QPointF
        from PyQt6.QtGui import QMouseEvent

        def mouse(kind, y):
            e = QMouseEvent(kind, QPointF(166, y), QPointF(166, y), Qt.MouseButton.LeftButton,
                            Qt.MouseButton.LeftButton, Qt.KeyboardModifier.NoModifier)
            {QEvent.Type.MouseButtonPress: w.mousePressEvent, QEvent.Type.MouseMove: w.mouseMoveEvent,
             QEvent.Type.MouseButtonRelease: w.mouseReleaseEvent}[kind](e)
        mouse(QEvent.Type.MouseButtonPress, 83)                                       # drag UP 24 px
        mouse(QEvent.Type.MouseMove, 59)
        mouse(QEvent.Type.MouseButtonRelease, 59)
        self.assertEqual(evs[2:], [(20, 1, 1)] * 3)                                   # 3 clicks clockwise
        n = len(evs)
        mouse(QEvent.Type.MouseButtonPress, 83)                                       # drag DOWN 16 px
        mouse(QEvent.Type.MouseMove, 99)
        mouse(QEvent.Type.MouseButtonRelease, 99)
        self.assertEqual(evs[n:], [(20, 1, -1)] * 2)                                  # 2 clicks counter-clockwise
        QTest.mouseClick(w, Qt.MouseButton.LeftButton, pos=QPoint(70, 433))           # first white key: id 32
        self.assertEqual(evs[-2:], [(32, 0, 1), (32, 0, 0)])
        w.t.stop()
        w.close()


class PanelFocusTests(unittest.TestCase):
    def test_focus_shows_big_widget_then_expires(self):
        import time
        from PyQt6.QtWidgets import QApplication
        from dcsfm1 import protocol as p
        from dcsfm1.device import DeviceLink
        from dcsfm1.gui.virtual_panel import FOCUS_S, VirtualPanel
        app = QApplication.instance() or QApplication([])
        box = {}
        link = DeviceLink(lambda b: box["dev"].feed(b))
        dev = VirtualFM1(lambda b: link.feed(b), UID)
        box["dev"] = dev
        dev.boot()
        w = VirtualPanel(dev)
        self.assertIsNone(w.focus_page())
        link.show(m.DisplayUpdate(0, "BRT", "50", "%", 0, m.W_KNOB, 128, 0))
        self.assertIsNone(w.focus_page())                       # not focused yet: list view
        link.send(m.T_FOCUS, bytes([0]))
        self.assertEqual(w.focus_page(), 0)
        w.cur[0] = 0.0
        w._tick()
        self.assertGreater(w.cur[0], 0)                         # knob eases toward its target
        dev.focus_at -= FOCUS_S + 1
        self.assertIsNone(w.focus_page())
        w.t.stop()
        w.close()
