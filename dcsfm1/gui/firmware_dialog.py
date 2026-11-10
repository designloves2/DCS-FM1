"""Firmware window: back up the installed firmware, install the DCS firmware, restore a backup,
restore M-VAVE's stock firmware. All USB work is M-Flasher's; the rules are firmware_manager's."""
from __future__ import annotations

import os
import threading
from typing import Callable, Optional

from PyQt6.QtCore import QObject, Qt, pyqtSignal
from PyQt6.QtWidgets import (QDialog, QFileDialog, QGridLayout, QHBoxLayout, QLabel, QLineEdit,
                             QMessageBox, QPlainTextEdit, QProgressBar, QPushButton, QVBoxLayout)

from ..flashtool.firmware_manager import FirmwareError, FirmwareManager
from ..flashtool.mflasher import MFlasher, MFlasherError, make
from ..settings import Settings


class Bridge(QObject):
    """Lets the worker thread log and ask the user, both executed on the GUI thread."""
    log = pyqtSignal(str)
    ask = pyqtSignal(str)
    done = pyqtSignal(str)          # "" = ok, else the error text

    def __init__(self) -> None:
        super().__init__()
        self._ev = threading.Event()
        self._answer = False
        self.auto_answer: Optional[bool] = None     # tests

    def confirm(self, msg: str) -> bool:            # called from the worker thread
        if self.auto_answer is not None:
            return self.auto_answer
        self._ev.clear()
        self.ask.emit(msg)
        self._ev.wait()
        return self._answer

    def answer(self, yes: bool) -> None:            # called on the GUI thread
        self._answer = yes
        self._ev.set()


class FirmwareDialog(QDialog):
    def __init__(self, ctl, settings: Optional[Settings] = None,
                 mf_factory: Optional[Callable[..., MFlasher]] = None, threaded: bool = True,
                 parent=None) -> None:
        super().__init__(parent)
        self.ctl = ctl
        self.settings = settings or Settings.load()
        self.mf_factory = mf_factory or make
        self.threaded = threaded
        self.bridge = Bridge()
        self.bridge.log.connect(self._append)
        self.bridge.ask.connect(self._ask)
        self.bridge.done.connect(self._finished)
        self.setWindowTitle("Firmware")
        self.resize(760, 640)
        self._busy = False
        self._build()
        # the Mapper must not hold the unit's MIDI ports while M-Flasher works
        self.ctl.stop()
        self.ctl.release_ports()
        self._append("The Mapper stopped and released the FM-1's MIDI ports.")

    # ---- layout ------------------------------------------------------------------------------
    def _path_row(self, grid: QGridLayout, row: int, label: str, value: str, pick) -> QLineEdit:
        ed = QLineEdit(value)
        b = QPushButton("Browse")
        b.clicked.connect(lambda: pick(ed))
        grid.addWidget(QLabel(label), row, 0)
        grid.addWidget(ed, row, 1)
        grid.addWidget(b, row, 2)
        return ed

    def _file(self, ed: QLineEdit, title: str, flt: str) -> None:
        p, _ = QFileDialog.getOpenFileName(self, title, os.path.dirname(ed.text()) or "", flt)
        if p:
            ed.setText(p)

    def _dir(self, ed: QLineEdit) -> None:
        p = QFileDialog.getExistingDirectory(self, "Backup folder", ed.text())
        if p:
            ed.setText(p)

    def _build(self) -> None:
        v = QVBoxLayout(self)
        note = QLabel("<b>Back up first.</b> The FM-1 may already run custom firmware (SLOOP, ...): the backup "
                      "saves whatever is on it, so you can always go back. Nothing is written without a verified "
                      "backup of what is on the unit now.")
        note.setWordWrap(True)
        v.addWidget(note)
        g = QGridLayout()
        v.addLayout(g)
        s = self.settings
        self.ed_exe = self._path_row(g, 0, "M-Flasher", s.mflasher_exe,
                                     lambda e: self._file(e, "M-Flasher executable", "Programs (*.exe);;All (*)"))
        self.ed_dcs = self._path_row(g, 1, "DCS firmware", s.dcs_package,
                                     lambda e: self._file(e, "DCS firmware package", "Packages (*.fwsc);;All (*)"))
        self.ed_stock = self._path_row(g, 2, "M-VAVE stock firmware", s.stock_package,
                                       lambda e: self._file(e, "M-VAVE stock package", "Packages (*.fwsc);;All (*)"))
        self.ed_dir = self._path_row(g, 3, "Backup folder", s.backup_dir, self._dir)

        self.lbl_unit = QLabel("Unit: not checked")
        self.lbl_unit.setWordWrap(True)
        v.addWidget(self.lbl_unit)
        row = QHBoxLayout()
        v.addLayout(row)
        self.btn = {}
        for key, text, fn in [("detect", "Check unit", self._detect),
                              ("backup", "1  Back up current firmware", self._backup),
                              ("dcs", "2  Install DCS firmware", self._install),
                              ("restore", "3  Restore a backup...", self._restore),
                              ("stock", "4  Restore M-VAVE stock", self._stock)]:
            b = QPushButton(text)
            b.clicked.connect(fn)
            row.addWidget(b)
            self.btn[key] = b
        self.bar = QProgressBar()
        self.bar.setRange(0, 1)
        v.addWidget(self.bar)
        self.logw = QPlainTextEdit()
        self.logw.setReadOnly(True)
        v.addWidget(self.logw, 1)

    # ---- plumbing --------------------------------------------------------------------------------
    def _append(self, s: str) -> None:
        self.logw.appendPlainText(s)

    def _ask(self, msg: str) -> None:
        r = QMessageBox.question(self, "Confirm", msg,
                                 QMessageBox.StandardButton.Yes | QMessageBox.StandardButton.No,
                                 QMessageBox.StandardButton.No)
        self.bridge.answer(r == QMessageBox.StandardButton.Yes)

    def _manager(self) -> FirmwareManager:
        s = self.settings
        s.mflasher_exe, s.dcs_package = self.ed_exe.text().strip(), self.ed_dcs.text().strip()
        s.stock_package, s.backup_dir = self.ed_stock.text().strip(), self.ed_dir.text().strip()
        s.save()
        mf = self.mf_factory(s.mflasher_exe or None, self.bridge.log.emit, s.backup_dir)
        return FirmwareManager(mf, s.backup_dir, self.bridge.log.emit, self.bridge.confirm)

    def _set_busy(self, busy: bool) -> None:
        self._busy = busy
        for b in self.btn.values():
            b.setEnabled(not busy)
        self.bar.setRange(0, 0 if busy else 1)

    def _run(self, task: Callable[[FirmwareManager], None]) -> None:
        if self._busy:
            return
        try:
            mgr = self._manager()
        except (MFlasherError, OSError) as e:
            QMessageBox.critical(self, "Firmware", str(e))
            return
        self._set_busy(True)

        def work() -> None:
            try:
                task(mgr)
                self.bridge.done.emit("")
            except (FirmwareError, MFlasherError, OSError) as e:
                self.bridge.done.emit(str(e) or e.__class__.__name__)
            except Exception as e:  # never leave the window stuck on "busy"
                self.bridge.done.emit(f"unexpected error: {e!r}")

        if self.threaded:
            threading.Thread(target=work, daemon=True).start()
        else:
            work()

    def _finished(self, err: str) -> None:
        self._set_busy(False)
        if err:
            self._append(f"ERROR: {err}")
            QMessageBox.warning(self, "Firmware", err)
        else:
            self._append("Done.")

    # ---- actions ------------------------------------------------------------------------------------
    def _detect(self) -> None:
        def task(m: FirmwareManager) -> None:
            i = m.inspect()
            self.bridge.log.emit(f"Unit {i.unit_id or 'unknown'}: {i.model}, firmware {i.firmware}, flash {i.flash_id}")
            n = len(m.backups(i.unit_id)) if i.unit_id else 0
            self.bridge.log.emit(f"{n} verified backup(s) of this unit in {m.backup_dir}")
            self.lbl_unit.setText(f"Unit {i.unit_id or 'unknown'} - runs {i.firmware or 'unknown'} - {n} backup(s)")
        self._run(task)

    def _backup(self) -> None:
        self._run(lambda m: m.backup_current())

    def _install(self) -> None:
        self._run(lambda m: m.install_dcs(self.ed_dcs.text().strip()))

    def _restore(self) -> None:
        p, _ = QFileDialog.getOpenFileName(self, "Backup to restore", self.ed_dir.text(), "Backups (*.bin)")
        if p:
            self._run(lambda m: m.restore_backup(p))

    def _stock(self) -> None:
        self._run(lambda m: m.restore_stock(self.ed_stock.text().strip()))

    def done_and_rescan(self) -> None:
        self.ctl.scan_ports()

    def closeEvent(self, e) -> None:  # noqa: N802
        if self._busy:
            e.ignore()
            return
        self.ctl.scan_ports()
        super().closeEvent(e)
