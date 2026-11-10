"""Firmware switching rules against a simulated m-flasher (tests/fake_mflasher.py).

These prove OUR rules (backup gate, verification, matching units, packages) and the wrapper's
parsing. They do not prove M-Flasher's own USB behaviour on a real FM-1.
"""
import hashlib
import json
import os
import shutil
import sys
import tempfile
import unittest

from dcsfm1.flashtool.firmware_manager import FirmwareError, FirmwareManager, load_record
from dcsfm1.flashtool.mflasher import MFlasher, MFlasherError, SubprocessRunner

HERE = os.path.dirname(os.path.abspath(__file__))
STUB = os.path.join(HERE, "fake_mflasher.py")
UID = "0123456789abcdef"
sys.path.insert(0, os.path.join(HERE, "..", "dcsfm1", "flashtool", "vendor"))
import fm1_install as I  # noqa: E402


def package(product):
    raw = bytearray((i * 7) & 0xFF for i in range(0x2000 + I.BLOCKS))
    for i in range(I.BLOCKS):
        raw[i * I.BLK + I.KEEP] = (ord(product[i]) + i + 1) & 0xFF if i < len(product) else 0x7D
    return bytes(raw)


class Base(unittest.TestCase):
    def setUp(self):
        self.d = tempfile.mkdtemp()
        os.environ["FAKE_MF_DIR"] = self.d
        for k in ("FAKE_MF_FLAKY", "FAKE_MF_FAIL"):
            os.environ.pop(k, None)
        self.set(mode="download", unit_id=UID, firmware="FM-1_016", flash_id="0xB36014", model="FM-1")
        seed = hashlib.sha256(b"FM-1_016").digest()
        open(os.path.join(self.d, "flash.bin"), "wb").write((seed * (1 << 20))[:1 << 20])
        self.bdir = os.path.join(self.d, "backups")
        self.logs, self.asked = [], []
        self.answer = True
        mf = MFlasher(SubprocessRunner([sys.executable, STUB]), self.logs.append)
        self.mgr = FirmwareManager(mf, self.bdir, self.logs.append, self.confirm)
        self.dcs = os.path.join(self.d, "dcsfm1.fwsc")
        self.stock = os.path.join(self.d, "stock.fwsc")
        open(self.dcs, "wb").write(package("FM-1_7700"))
        open(self.stock, "wb").write(package("FM-1_015"))

    def tearDown(self):
        shutil.rmtree(self.d, ignore_errors=True)

    def confirm(self, msg):
        self.asked.append(msg)
        return self.answer

    def state(self):
        return json.load(open(os.path.join(self.d, "state.json")))

    def set(self, **kw):
        p = os.path.join(self.d, "state.json")
        s = json.load(open(p)) if os.path.exists(p) else {}
        s.update(kw)
        json.dump(s, open(p, "w"))

    def flash(self):
        return open(os.path.join(self.d, "flash.bin"), "rb").read()


class BackupTests(Base):
    def test_backup_is_verified_unique_and_tied_to_the_unit(self):
        rec = self.mgr.backup_current()
        self.assertEqual((rec.unit_id, rec.firmware), (UID, "FM-1_016"))
        self.assertEqual(rec.sha256, hashlib.sha256(self.flash()).hexdigest())
        self.assertEqual(len(self.mgr.backups(UID)), 1)           # the second identical read was dropped
        self.assertEqual(self.mgr.backups("ffffffffffffffff"), [])

    def test_unstable_reads_refused(self):
        os.environ["FAKE_MF_FLAKY"] = "1"
        with self.assertRaises(FirmwareError):
            self.mgr.backup_current()

    def test_running_unit_is_switched_to_download_mode(self):
        self.set(mode="running")
        self.mgr.backup_current()
        self.assertEqual(self.state()["mode"], "download")
        self.assertTrue(any("download mode" in l for l in self.logs))

    def test_no_unit_gives_a_hint(self):
        self.set(mode="none")
        with self.assertRaises(FirmwareError) as e:
            self.mgr.backup_current()
        self.assertIn("OCT-", str(e.exception))

    def test_unknown_unit_id_refused(self):
        self.set(unit_id="–")
        with self.assertRaises(FirmwareError):
            self.mgr.backup_current()


class InstallGateTests(Base):
    def test_no_backup_no_install(self):
        before = self.flash()
        with self.assertRaises(FirmwareError):
            self.mgr.install_dcs(self.dcs)
        self.assertEqual(self.flash(), before)
        self.assertEqual(self.state().get("writes", 0), 0)

    def test_backup_then_install_dcs(self):
        orig = self.flash()
        self.mgr.backup_current()
        self.mgr.install_dcs(self.dcs)
        self.assertEqual(self.state()["firmware"], "FM-1_7700")
        self.assertNotEqual(self.flash(), orig)
        self.assertIn("FM-1_016", self.asked[0])                  # the user is told what is replaced

    def test_declined_confirmation_changes_nothing(self):
        self.mgr.backup_current()
        self.answer = False
        self.mgr.install_dcs(self.dcs)
        self.assertEqual(self.state().get("writes", 0), 0)
        self.assertEqual(self.state()["firmware"], "FM-1_016")

    def test_custom_firmware_unit_needs_its_own_backup(self):
        """SLOOP-like firmware installed: a backup of stock does not unlock the install."""
        self.mgr.backup_current()                                 # backup of FM-1_016
        self.set(firmware="SLOOP_100")                            # the unit now runs something else
        with self.assertRaises(FirmwareError) as e:
            self.mgr.install_dcs(self.dcs)
        self.assertIn("SLOOP_100", str(e.exception))
        self.mgr.backup_current()                                 # backed up as it is now
        self.mgr.install_dcs(self.dcs)
        self.assertEqual(self.state()["firmware"], "FM-1_7700")

    def test_other_units_backup_does_not_unlock(self):
        self.mgr.backup_current()
        self.set(unit_id="aaaaaaaaaaaaaaaa")
        with self.assertRaises(FirmwareError):
            self.mgr.install_dcs(self.dcs)

    def test_wrong_packages_refused(self):
        self.mgr.backup_current()
        with self.assertRaises(FirmwareError):
            self.mgr.install_dcs(self.stock)                      # stock is not the DCS firmware
        junk = os.path.join(self.d, "junk.fwsc")
        open(junk, "wb").write(b"hello")
        with self.assertRaises(FirmwareError):
            self.mgr.install_dcs(junk)
        with self.assertRaises(FirmwareError):
            self.mgr.install_dcs(os.path.join(self.d, "missing.fwsc"))
        self.assertEqual(self.state().get("writes", 0), 0)

    def test_tool_failure_is_reported(self):
        self.mgr.backup_current()
        os.environ["FAKE_MF_FAIL"] = "firmware"
        with self.assertRaises(MFlasherError):
            self.mgr.install_dcs(self.dcs)


class RestoreTests(Base):
    def test_restore_backup_brings_the_original_back(self):
        orig = self.flash()
        rec = self.mgr.backup_current()
        self.mgr.install_dcs(self.dcs)
        self.assertNotEqual(self.flash(), orig)
        self.mgr.restore_backup(rec.bin_path)
        self.assertEqual(self.flash(), orig)
        self.assertEqual(self.state()["firmware"], "FM-1_016")

    def test_restore_checks_unit_and_integrity(self):
        rec = self.mgr.backup_current()
        self.set(unit_id="aaaaaaaaaaaaaaaa")
        with self.assertRaises(FirmwareError):
            self.mgr.restore_backup(rec.bin_path)
        self.set(unit_id=UID)
        with open(rec.bin_path, "r+b") as f:
            f.seek(500)
            f.write(b"\x00\x01")
        with self.assertRaises(FirmwareError):
            self.mgr.restore_backup(rec.bin_path)
        with self.assertRaises(FirmwareError):
            load_record(rec.bin_path)
        self.assertEqual(self.mgr.backups(UID), [])               # a damaged backup is never offered

    def test_restore_saves_what_is_on_the_unit_first(self):
        rec = self.mgr.backup_current()
        self.set(firmware="SLOOP_100")                            # something not backed up is installed
        self.mgr.restore_backup(rec.bin_path)                     # still allowed: a verified backup replaces it
        self.assertEqual(self.state()["firmware"], "FM-1_016")
        self.assertTrue(any(r.firmware == "SLOOP_100" for r in self.mgr.backups(UID)),
                        "the replaced firmware was saved first")

    def test_restore_stock_needs_stock_package_and_backup(self):
        with self.assertRaises(FirmwareError):
            self.mgr.restore_stock(self.stock)                    # no backup yet
        self.mgr.backup_current()
        with self.assertRaises(FirmwareError):
            self.mgr.restore_stock(self.dcs)                      # DCS package is not stock
        self.mgr.restore_stock(self.stock)
        self.assertEqual(self.state()["firmware"], "FM-1_015")


class DialogTests(Base):
    """The Firmware window drives the same manager (offscreen, synchronous)."""

    def setUp(self):
        super().setUp()
        os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
        from PyQt6.QtWidgets import QMessageBox
        self.shown = []
        saved = {n: getattr(QMessageBox, n) for n in ("warning", "critical", "question", "information")}
        for n in saved:       # a modal box would wait for a click forever: record it and answer
            setattr(QMessageBox, n, staticmethod(
                lambda *a, **k: (self.shown.append(a[2] if len(a) > 2 else ""), QMessageBox.StandardButton.Yes)[1]))
        self.addCleanup(lambda: [setattr(QMessageBox, n, f) for n, f in saved.items()])

    def test_buttons_run_the_four_functions(self):
        os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
        from PyQt6.QtWidgets import QApplication
        from dcsfm1.controller import AppController
        from dcsfm1.gui.firmware_dialog import FirmwareDialog
        from dcsfm1.settings import Settings
        app = QApplication.instance() or QApplication([])
        ctl = AppController(multicast=False)
        st = Settings(mflasher_exe="x", dcs_package=self.dcs, stock_package=self.stock, backup_dir=self.bdir)
        mf = MFlasher(SubprocessRunner([sys.executable, STUB]), lambda s: None)
        dlg = FirmwareDialog(ctl, st, mf_factory=lambda exe, log, bdir: MFlasher(mf.runner, log, bdir),
                             threaded=False)
        dlg.bridge.auto_answer = True
        orig = self.flash()
        import dcsfm1.settings as S
        S.settings_path = lambda: os.path.join(self.d, "settings.json")      # do not touch the real settings
        dlg.btn["detect"].click()
        self.assertIn("firmware FM-1_016", dlg.logw.toPlainText())
        dlg.btn["backup"].click()
        self.assertEqual(len(self.mgr.backups(UID)), 1)
        dlg.btn["dcs"].click()
        self.assertEqual(self.state()["firmware"], "FM-1_7700")
        dlg._run(lambda m: m.restore_backup(self.mgr.backups(UID)[-1].bin_path))      # button 3 asks for a file
        self.assertEqual(self.flash(), orig)
        dlg.btn["stock"].click()
        self.assertEqual(self.state()["firmware"], "FM-1_015")
        self.assertNotIn("ERROR", dlg.logw.toPlainText())
        dlg.btn["dcs"].click()                                                 # stock now: no backup of it yet
        self.assertIn("No verified backup", self.shown[-1])
        dlg.btn["backup"].click()                                              # back up the current (stock) state
        dlg.bridge.auto_answer = False                                         # declined: nothing happens
        before = self.state()["writes"]
        dlg.btn["dcs"].click()
        self.assertEqual(self.state()["writes"], before)
        ctl.shutdown()

    def test_errors_are_shown_not_swallowed(self):
        os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
        from PyQt6.QtWidgets import QApplication, QMessageBox
        from dcsfm1.controller import AppController
        from dcsfm1.gui.firmware_dialog import FirmwareDialog
        from dcsfm1.settings import Settings
        app = QApplication.instance() or QApplication([])
        ctl = AppController(multicast=False)
        st = Settings(mflasher_exe="x", dcs_package=self.dcs, stock_package=self.stock, backup_dir=self.bdir)
        mf = MFlasher(SubprocessRunner([sys.executable, STUB]), lambda s: None)
        dlg = FirmwareDialog(ctl, st, mf_factory=lambda exe, log, bdir: MFlasher(mf.runner, log, bdir),
                             threaded=False)
        shown = self.shown
        import dcsfm1.settings as S
        S.settings_path = lambda: os.path.join(self.d, "settings.json")
        dlg.btn["dcs"].click()                                                  # no backup yet
        self.assertTrue(shown and "No verified backup" in shown[0])
        self.assertEqual(self.state().get("writes", 0), 0)
        self.assertTrue(dlg.btn["dcs"].isEnabled())                             # not stuck busy
        ctl.shutdown()


class RealMFlasherSmoke(unittest.TestCase):
    """Only when the real m-flasher.exe is built here. No FM-1 is touched: read-only commands."""

    @unittest.skipUnless(__import__("dcsfm1.flashtool.mflasher", fromlist=["x"]).find_exe(), "m-flasher not built")
    def test_real_tool_starts_and_lists_units(self):
        from dcsfm1.flashtool import mflasher as M
        mf = M.make(backup_dir=tempfile.mkdtemp())
        self.assertIsInstance(mf.find(), list)
        out = []
        code = M.SubprocessRunner([M.find_exe()]).run(["--version"], out.append, 30)
        self.assertEqual(code, 0)
        self.assertRegex(out[0], r"^\d+\.\d+\.\d+")


if __name__ == "__main__":
    unittest.main()
