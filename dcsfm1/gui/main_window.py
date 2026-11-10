"""Main window (spec 5.1 / 9.1): status bar, device list, mapping editor,
DCS-BIOS control browser, log."""
from __future__ import annotations

from typing import List, Optional

from PyQt6.QtCore import Qt, QTimer
from PyQt6.QtWidgets import (QAbstractItemView, QCheckBox, QComboBox, QDoubleSpinBox,
                             QFileDialog, QFormLayout, QGroupBox, QHBoxLayout, QLabel,
                             QLineEdit, QListWidget, QListWidgetItem, QMainWindow,
                             QMessageBox, QPlainTextEdit, QPushButton, QSpinBox,
                             QSplitter, QTableWidget, QTableWidgetItem, QVBoxLayout,
                             QWidget)

from ..controller import AppController
from ..mapping import Action, Mapping

ACTIONS = ["", "INC", "DEC", "TOGGLE", "SET", "PRESS", "RELEASE", "CYCLE"]
MODES = ["always", "on_input", "on_change"]
STATE_COLOR = {"online": "#3a8a2a", "offline": "#777", "no signal": "#b85000",
               "conflict": "#aa2222"}


def _act_text(a: Optional[Action]) -> str:
    if not a:
        return ""
    if a.action in ("INC", "DEC"):
        return f"{a.action}x{a.step}"
    if a.action == "SET":
        return f"SET {a.value}"
    return a.action


class MainWindow(QMainWindow):
    def __init__(self, ctl: AppController) -> None:
        super().__init__()
        self.ctl = ctl
        self.setWindowTitle("DCS-FM1 Mapper")
        self.resize(1280, 780)
        self._selected_uid: Optional[str] = None
        self._building = False
        ctl.on_message = self._log
        self._build()
        self._timers()
        self.refresh_all()

    # ---- layout -----------------------------------------------------------------------
    def _build(self) -> None:
        root = QWidget()
        self.setCentralWidget(root)
        v = QVBoxLayout(root)

        top = QHBoxLayout()
        self.lbl_bios = QLabel()
        self.lbl_devs = QLabel()
        self.btn_scan = QPushButton("Scan FM-1")
        self.btn_run = QPushButton("RUN")
        self.btn_stop = QPushButton("STOP")
        self.btn_fw = QPushButton("Firmware...")
        self.btn_save = QPushButton("Save profile")
        self.btn_load = QPushButton("Load profile")
        for w in (self.lbl_bios, self.lbl_devs):
            top.addWidget(w)
        top.addStretch()
        for b in (self.btn_scan, self.btn_fw, self.btn_load, self.btn_save, self.btn_run, self.btn_stop):
            top.addWidget(b)
        v.addLayout(top)

        split = QSplitter()
        v.addWidget(split, 1)

        # left: devices
        left = QWidget()
        lv = QVBoxLayout(left)
        lv.addWidget(QLabel("Devices"))
        self.dev_list = QListWidget()
        lv.addWidget(self.dev_list)
        self.alias_edit = QLineEdit()
        self.alias_edit.setPlaceholderText("alias")
        lv.addWidget(self.alias_edit)
        split.addWidget(left)

        # center: mappings + editor
        mid = QWidget()
        mv = QVBoxLayout(mid)
        row = QHBoxLayout()
        self.lbl_input = QLabel("Input: (press Learn, then operate the FM-1)")
        self.btn_learn = QPushButton("Learn")
        self.btn_assign = QPushButton("Assign selected control")
        self.btn_delete = QPushButton("Delete mapping")
        row.addWidget(self.lbl_input, 1)
        for b in (self.btn_learn, self.btn_assign, self.btn_delete):
            row.addWidget(b)
        mv.addLayout(row)
        self.table = QTableWidget(0, 6)
        self.table.setHorizontalHeaderLabels(
            ["Input", "Control", "CW / Press", "CCW / Release", "Long", "Display"])
        self.table.horizontalHeader().setStretchLastSection(True)
        self.table.setSelectionBehavior(QAbstractItemView.SelectionBehavior.SelectRows)
        self.table.setEditTriggers(QAbstractItemView.EditTrigger.NoEditTriggers)
        mv.addWidget(self.table, 1)
        mv.addWidget(self._editor())
        split.addWidget(mid)

        # right: control browser
        right = QWidget()
        rv = QVBoxLayout(right)
        self.search = QLineEdit()
        self.search.setPlaceholderText("Search F/A-18C controls...")
        self.ctl_list = QListWidget()
        self.ctl_info = QLabel()
        self.ctl_info.setWordWrap(True)
        rv.addWidget(self.search)
        rv.addWidget(self.ctl_list, 1)
        rv.addWidget(self.ctl_info)
        split.addWidget(right)
        split.setSizes([220, 640, 380])

        self.log = QPlainTextEdit()
        self.log.setReadOnly(True)
        self.log.setMaximumBlockCount(1000)
        self.log.setFixedHeight(130)
        v.addWidget(self.log)

        # signals
        self.btn_scan.clicked.connect(self._scan)
        self.btn_fw.clicked.connect(self._firmware)
        self.btn_run.clicked.connect(self._run)
        self.btn_stop.clicked.connect(self._stop)
        self.btn_save.clicked.connect(self._save)
        self.btn_load.clicked.connect(self._load)
        self.btn_learn.clicked.connect(self._learn)
        self.btn_assign.clicked.connect(self._assign)
        self.btn_delete.clicked.connect(self._delete)
        self.dev_list.currentItemChanged.connect(self._dev_changed)
        self.alias_edit.editingFinished.connect(self._alias_changed)
        self.table.itemSelectionChanged.connect(self._map_selected)
        self.search.textChanged.connect(self._fill_controls)
        self.ctl_list.currentItemChanged.connect(self._ctl_changed)
        self.ctl_list.itemDoubleClicked.connect(lambda _i: self._assign())
        self._fill_controls()

    def _editor(self) -> QGroupBox:
        g = QGroupBox("Selected mapping")
        f = QFormLayout(g)
        self.cb = {}
        for key in ("clockwise", "counterclockwise", "press", "release", "long_press"):
            c = QComboBox()
            c.addItems(ACTIONS)
            self.cb[key] = c
            f.addRow(key.replace("_", " "), c)
            c.currentTextChanged.connect(self._edit_changed)
        self.sp_step = QSpinBox()
        self.sp_step.setRange(1, 64)
        self.sp_value = QSpinBox()
        self.sp_value.setRange(0, 65535)
        self.chk_invert = QCheckBox("invert direction / pot")
        self.ed_label = QLineEdit()
        self.ed_label.setMaxLength(16)
        self.ed_unit = QLineEdit()
        self.ed_unit.setMaxLength(4)
        self.cb_mode = QComboBox()
        self.cb_mode.addItems(MODES)
        self.sp_hold = QDoubleSpinBox()
        self.sp_hold.setRange(0.2, 30)
        self.chk_disp = QCheckBox("show on FM-1 display")
        f.addRow("step (xN)", self.sp_step)
        f.addRow("SET value", self.sp_value)
        f.addRow(self.chk_invert)
        f.addRow(self.chk_disp)
        f.addRow("label", self.ed_label)
        f.addRow("unit", self.ed_unit)
        f.addRow("display mode", self.cb_mode)
        f.addRow("hold (s)", self.sp_hold)
        for w in (self.sp_step, self.sp_value, self.sp_hold):
            w.valueChanged.connect(self._edit_changed)
        for w in (self.ed_label, self.ed_unit):
            w.editingFinished.connect(self._edit_changed)
        self.chk_invert.toggled.connect(self._edit_changed)
        self.chk_disp.toggled.connect(self._edit_changed)
        self.cb_mode.currentTextChanged.connect(self._edit_changed)
        return g

    def _timers(self) -> None:
        self.t_poll = QTimer(self)
        self.t_poll.timeout.connect(self.ctl.poll)
        self.t_poll.start(5)  # rtmidi/WinMM must be polled on the opening thread
        self.t_tick = QTimer(self)
        self.t_tick.timeout.connect(self._tick)
        self.t_tick.start(50)
        self.t_slow = QTimer(self)
        self.t_slow.timeout.connect(self._slow)
        self.t_slow.start(1000)

    # ---- periodic ----------------------------------------------------------------------------
    def _tick(self) -> None:
        self.ctl.runtime.tick()
        if self.ctl.pending_learn:
            uid, t, i = self.ctl.pending_learn
            self.lbl_input.setText(f"Input: {t} {i}  (choose a control, then Assign)")

    def _slow(self) -> None:
        for c in self.ctl.runtime.check_connections():
            self._log(c)
        self.refresh_status()
        self.refresh_devices()

    # ---- refresh -------------------------------------------------------------------------------
    def refresh_all(self) -> None:
        self.refresh_status()
        self.refresh_devices()
        self.refresh_table()

    def refresh_status(self) -> None:
        st = self.ctl.dcsbios_state()
        col = {"live": "#3a8a2a", "waiting": "#b85000", "stale": "#b85000",
               "error": "#aa2222"}[st]
        self.lbl_bios.setText(f'DCS-BIOS: <b style="color:{col}">{st}</b>   '
                              f'({len(self.ctl.catalog.controls)} controls)')
        online = sum(1 for _u, _a, s in self.ctl.devices() if s == "online")
        self.lbl_devs.setText(f"FM-1 online: <b>{online}</b>   "
                              f"{'<b style=color:#3a8a2a>RUNNING</b>' if self.ctl.runtime.engine.running else 'stopped'}")

    def refresh_devices(self) -> None:
        cur = self._selected_uid
        self.dev_list.blockSignals(True)
        self.dev_list.clear()
        for uid, alias, st in self.ctl.devices():
            it = QListWidgetItem(f"{alias}  [{st}]\n{uid[:12]}")
            it.setData(Qt.ItemDataRole.UserRole, uid)
            it.setForeground(Qt.GlobalColor.white if st == "online" else Qt.GlobalColor.gray)
            self.dev_list.addItem(it)
            if uid == cur:
                self.dev_list.setCurrentItem(it)
        self.dev_list.blockSignals(False)

    def refresh_table(self) -> None:
        dev = self.ctl.device_profile(self._selected_uid) if self._selected_uid else None
        mps = dev.mappings if dev else []
        self.table.setRowCount(len(mps))
        for r, mp in enumerate(mps):
            vals = [f"{mp.input_type} {mp.input_id}", mp.control_id,
                    _act_text(mp.clockwise or mp.press),
                    _act_text(mp.counterclockwise or mp.release),
                    _act_text(mp.long_press),
                    f"p{mp.display.page} {mp.display.mode}" if mp.display.enabled else "off"]
            for c, t in enumerate(vals):
                it = QTableWidgetItem(t)
                it.setData(Qt.ItemDataRole.UserRole, mp.mapping_id)
                self.table.setItem(r, c, it)

    def _fill_controls(self) -> None:
        q = self.search.text().strip()
        items = self.ctl.catalog.search(q) if q else list(self.ctl.catalog.controls.values())
        self.ctl_list.clear()
        for c in sorted(items, key=lambda c: c.identifier)[:600]:
            kinds = ("in" if c.has_input else "") + ("/out" if c.has_output else "")
            it = QListWidgetItem(f"{c.identifier}   [{kinds or '-'}]")
            it.setData(Qt.ItemDataRole.UserRole, c.identifier)
            self.ctl_list.addItem(it)

    # ---- selection --------------------------------------------------------------------------------
    def _dev_changed(self, cur, _prev) -> None:
        self._selected_uid = cur.data(Qt.ItemDataRole.UserRole) if cur else None
        d = self.ctl.device_profile(self._selected_uid) if self._selected_uid else None
        self.alias_edit.setText(d.alias if d else "")
        self.refresh_table()

    def _alias_changed(self) -> None:
        d = self.ctl.device_profile(self._selected_uid) if self._selected_uid else None
        if d and d.alias != self.alias_edit.text():
            d.alias = self.alias_edit.text()
            self.refresh_devices()

    def _current_mapping(self) -> Optional[Mapping]:
        rows = self.table.selectionModel().selectedRows()
        d = self.ctl.device_profile(self._selected_uid) if self._selected_uid else None
        if not rows or not d:
            return None
        mid = self.table.item(rows[0].row(), 0).data(Qt.ItemDataRole.UserRole)
        return next((m for m in d.mappings if m.mapping_id == mid), None)

    def _map_selected(self) -> None:
        mp = self._current_mapping()
        self._building = True
        try:
            for k, c in self.cb.items():
                a = getattr(mp, k) if mp else None
                c.setCurrentText(a.action if a else "")
            first = next((getattr(mp, k) for k in ("clockwise", "press") if mp and getattr(mp, k)), None)
            self.sp_step.setValue(first.step if first else 1)
            sv = next((getattr(mp, k) for k in self.cb if mp and getattr(mp, k)
                       and getattr(mp, k).action == "SET"), None)
            self.sp_value.setValue(sv.value or 0 if sv else 0)
            self.chk_invert.setChecked(bool(mp and mp.invert))
            self.chk_disp.setChecked(bool(mp and mp.display.enabled))
            self.ed_label.setText(mp.display.label if mp else "")
            self.ed_unit.setText(mp.display.unit if mp else "")
            self.cb_mode.setCurrentText(mp.display.mode if mp else "always")
            self.sp_hold.setValue(mp.display.hold_s if mp else 2.0)
        finally:
            self._building = False

    def _edit_changed(self, *_a) -> None:
        if self._building:
            return
        mp = self._current_mapping()
        if not mp:
            return
        for k, c in self.cb.items():
            name = c.currentText()
            if not name:
                setattr(mp, k, None)
                continue
            setattr(mp, k, Action(name, step=self.sp_step.value(),
                                  value=self.sp_value.value() if name == "SET" else None,
                                  values=getattr(getattr(mp, k), "values", []) or []))
        mp.invert = self.chk_invert.isChecked()
        d = mp.display
        d.enabled = self.chk_disp.isChecked()
        d.label, d.unit = self.ed_label.text(), self.ed_unit.text()
        d.mode, d.hold_s = self.cb_mode.currentText(), self.sp_hold.value()
        row = self.table.currentRow()
        self.refresh_table()
        if row >= 0:
            self.table.selectRow(row)

    def _ctl_changed(self, cur, _prev) -> None:
        if not cur:
            self.ctl_info.setText("")
            return
        c = self.ctl.catalog.controls[cur.data(Qt.ItemDataRole.UserRole)]
        ins = ", ".join(f"{i.interface}" + (f"({i.argument})" if i.argument else "")
                        for i in c.inputs) or "none (output only)"
        self.ctl_info.setText(f"<b>{c.identifier}</b><br>{c.description}<br>"
                              f"category: {c.category}<br>inputs: {ins}<br>"
                              f"outputs: {len(c.outputs)}")

    # ---- actions ---------------------------------------------------------------------------------------
    def _log(self, s: str) -> None:
        self.log.appendPlainText(s)

    def _firmware(self) -> None:
        from .firmware_dialog import FirmwareDialog
        dlg = FirmwareDialog(self.ctl, parent=self)
        dlg.exec()
        self.refresh_all()

    def _scan(self) -> None:
        n = self.ctl.scan_ports()
        self._log(f"scan: {n} FM-1 port(s)")
        self.refresh_all()

    def _run(self) -> None:
        errs = self.ctl.run()
        if errs:
            QMessageBox.warning(self, "RUN refused", "\n".join(errs[:20]))
        self.refresh_status()

    def _stop(self) -> None:
        self.ctl.stop()
        self.refresh_status()

    def _learn(self) -> None:
        if not self._selected_uid:
            QMessageBox.information(self, "Learn", "Select a device first.")
            return
        self.ctl.start_learn(self._selected_uid)
        self.lbl_input.setText("Learning... operate a button or turn a knob on the FM-1")

    def _assign(self) -> None:
        it = self.ctl_list.currentItem()
        pl = self.ctl.pending_learn
        if not it or not pl or pl[0] != self._selected_uid:
            QMessageBox.information(self, "Assign", "Learn an input and select a control first.")
            return
        mp = self.ctl.assign(pl[0], pl[1], pl[2], it.data(Qt.ItemDataRole.UserRole))
        self._log(f"assigned {mp.input_type} {mp.input_id} -> {mp.control_id}")
        self.refresh_table()

    def _delete(self) -> None:
        mp = self._current_mapping()
        if mp and self._selected_uid:
            self.ctl.delete_mapping(self._selected_uid, mp.mapping_id)
            self.refresh_table()

    def _save(self) -> None:
        p, _ = QFileDialog.getSaveFileName(self, "Save profile", "profile.json", "JSON (*.json)")
        if p:
            self.ctl.save_profile(p)
            self._log(f"saved {p}")

    def _load(self) -> None:
        p, _ = QFileDialog.getOpenFileName(self, "Load profile", "", "JSON (*.json)")
        if not p:
            return
        try:
            self.ctl.load_profile(p)
        except (OSError, ValueError, KeyError) as e:
            QMessageBox.critical(self, "Load failed", str(e))
            return
        self._log(f"loaded {p}")
        self.refresh_all()

    def closeEvent(self, ev) -> None:  # noqa: N802 (Qt API)
        self.ctl.shutdown()
        super().closeEvent(ev)


def apply_dark(app) -> None:
    from PyQt6.QtGui import QColor, QPalette
    app.setStyle("Fusion")
    p = QPalette()
    for role, col in [(QPalette.ColorRole.Window, "#2b2b2b"), (QPalette.ColorRole.WindowText, "#ddd"),
                      (QPalette.ColorRole.Base, "#1f1f1f"), (QPalette.ColorRole.Text, "#ddd"),
                      (QPalette.ColorRole.Button, "#3a3a3a"), (QPalette.ColorRole.ButtonText, "#ddd"),
                      (QPalette.ColorRole.Highlight, "#b85000"),
                      (QPalette.ColorRole.HighlightedText, "#fff")]:
        p.setColor(role, QColor(col))
    app.setPalette(p)
