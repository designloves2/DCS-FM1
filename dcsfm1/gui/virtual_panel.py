"""Virtual FM-1 drawn after the real front panel (M-VAVE FM-1 user manual).

Input ids are the firmware's (firmware/dcs_fm1/app.c): buttons 1..14, encoders 20..26,
MASTER 30, keys 32..58. Mouse: click = press/release (hold 0.6 s = long press);
knobs: press and drag UP = clockwise, DOWN = counter-clockwise (the wheel works too); MASTER: same.
"""
from __future__ import annotations

import math
import time
from typing import List, Optional

from PyQt6.QtCore import QPointF, QRectF, Qt, QTimer
from PyQt6.QtGui import QColor, QFont, QPainter, QPen
from PyQt6.QtWidgets import QWidget

from .. import messages as m
from ..device import VirtualFM1

W, H = 870, 520                      # design size (panel area of the manual's drawing)
WHITE_KEYS = [0, 2, 4, 6, 7, 9, 11, 12, 14, 16, 18, 19, 21, 23, 24, 26]   # plat.h PLAT_WHITE_KEYS
BLACK_KEYS = [1, 3, 5, 8, 10, 13, 15, 17, 20, 22, 25]                      # plat.h PLAT_BLACK_KEYS
BLACK_X = [95, 143, 191, 288, 337, 433, 482, 530, 626, 675, 772]
BLACK_LABELS = ["OP1", "OP2", "OP3", "OP4", "OP5", "OP6", "PIT", "GLO", "MONO", "POLY", ""]
BTN_LABELS = ["FX", "SEL", "ENV", "LFO", "EDIT", "GLO", "HOME", "SAVE", "ARP", "SEQ", "PLAY\nSTOP", "REC"]
BTN_X = [499, 553, 607, 661, 714, 768]
LONG_MS = 600
DRAG_PX = 8.0                      # design pixels of vertical drag per knob click
PLATE = '#6fd6bd'                          # mint plates: keyboard bed, button block, OCT block
KEY_MINT, KEY_LIT = '#a6ecda', '#f0fffa'   # all 27 keys and the 14 buttons: mint; lighter while held
INK = '#0f2b25'                            # dark printing on the mint parts
FOCUS_S = 3.0                      # keep in step with firmware FOCUS_MS
# F/A-18C night cockpit: fluorescent lime-green instrument lighting on black (LCD colours)
LIME, LIME_LIGHT, LIME_LABEL = '#aaff28', '#e6ffa8', '#5f9a1c'
LIME_DIM, LIME_TRACK, LIME_LINE, LIME_OFF = '#2c4a10', '#1d3309', '#14240a', QColor('#1d3309')
LIME_C = QColor('#aaff28')


class Item:
    def __init__(self, kind: str, ident: int, label: str, rect: QRectF) -> None:
        self.kind, self.id, self.label, self.rect = kind, ident, label, rect


def build_items() -> List[Item]:
    it: List[Item] = []
    for i, lab in enumerate(BTN_LABELS):                     # ids 1..12, two rows of six
        x, y = BTN_X[i % 6], 179 if i < 6 else 232
        it.append(Item("btn", 1 + i, lab, QRectF(x - 22, y - 20, 44, 40)))
    it.append(Item("btn", 13, "OCT-", QRectF(87 - 25, 244 - 17, 50, 34)))
    it.append(Item("btn", 14, "OCT+", QRectF(154 - 25, 244 - 17, 50, 34)))
    knobs = [("MASTER", 30, 74, 83), ("SELECT", 20, 166, 83), ("PRESETS", 22, 74, 174),
             ("ALGORITHM", 21, 166, 174), ("KNOB1", 23, 489, 83), ("KNOB2", 24, 585, 83),
             ("KNOB3", 25, 682, 83), ("KNOB4", 26, 779, 83)]
    for lab, ident, x, y in knobs:
        it.append(Item("pot" if ident == 30 else "enc", ident, lab, QRectF(x - 23, y - 23, 46, 46)))
    for i, k in enumerate(BLACK_KEYS):
        it.append(Item("key", 32 + k, BLACK_LABELS[i], QRectF(BLACK_X[i] - 20, 311, 40, 72)))
    for i, k in enumerate(WHITE_KEYS):
        it.append(Item("key", 32 + k, "", QRectF(70 + i * 48.5 - 20, 395, 40, 78)))
    return it


class VirtualPanel(QWidget):
    def __init__(self, dev: VirtualFM1, parent: Optional[QWidget] = None) -> None:
        super().__init__(parent)
        self.dev = dev
        self.items = build_items()
        self.down: Optional[Item] = None
        self.drag: Optional[Item] = None     # knob being dragged
        self.drag_y = 0.0
        self.drag_acc = 0.0
        self.long_sent = False
        self.master = 0
        self.cur: dict = {}                  # page -> displayed knob position 0..255 (animated)
        self.turned: dict = {}               # encoder id -> last direction, for a brief highlight
        self.setWindowTitle("Virtual FM-1")
        self.setMinimumSize(W // 2, H // 2)
        self.resize(int(W * 1.15), int(H * 1.15))
        self.setMouseTracking(False)
        self.t = QTimer(self)
        self.t.timeout.connect(self._tick)
        self.t.start(33)
        self.hb = QTimer(self)                # like the firmware: a heartbeat every second
        self.hb.timeout.connect(lambda: self.dev.tick_heartbeat(time.monotonic()))
        self.hb.start(250)
        self.hold = QTimer(self)
        self.hold.setSingleShot(True)
        self.hold.timeout.connect(self._long)

    # ---- geometry ---------------------------------------------------------------------
    def _scale(self) -> float:
        return min(self.width() / W, self.height() / H)

    def _to_design(self, p: QPointF) -> QPointF:
        s = self._scale()
        ox, oy = (self.width() - W * s) / 2, (self.height() - H * s) / 2
        return QPointF((p.x() - ox) / s, (p.y() - oy) / s)

    def _hit(self, p: QPointF) -> Optional[Item]:
        d = self._to_design(p)
        for it in self.items:
            if it.kind in ("enc", "pot"):
                c = it.rect.center()
                if math.hypot(d.x() - c.x(), d.y() - c.y()) <= 24:
                    return it
            elif it.rect.contains(d):
                return it
        return None

    # ---- mouse ----------------------------------------------------------------------------
    def mousePressEvent(self, e) -> None:  # noqa: N802
        it = self._hit(e.position())
        if not it:
            return
        if it.kind in ("btn", "key"):
            self.down, self.long_sent = it, False
            self.dev.press(it.id)
            self.hold.start(LONG_MS)
        elif it.kind in ("enc", "pot"):
            self.drag, self.drag_y, self.drag_acc = it, self._to_design(e.position()).y(), 0.0
            self.turned[it.id] = 0
        self.update()

    def mouseMoveEvent(self, e) -> None:  # noqa: N802
        """Dragging a knob: up = clockwise, down = counter-clockwise."""
        if not self.drag:
            return
        y = self._to_design(e.position()).y()
        self.drag_acc += self.drag_y - y              # screen y grows downwards: up = positive
        self.drag_y = y
        steps = int(self.drag_acc / DRAG_PX)
        if steps:
            self.drag_acc -= steps * DRAG_PX
            self._knob_steps(self.drag, steps)
        self.update()

    def _knob_steps(self, it: Item, steps: int) -> None:
        if it.kind == "enc":
            d = 1 if steps > 0 else -1
            for _ in range(abs(steps)):
                self._turn(it, d)
        else:
            self.master = max(0, min(127, self.master + steps * 3))
            self.dev._event(30, m.KIND_POT, self.master)

    def mouseReleaseEvent(self, e) -> None:  # noqa: N802
        if self.drag:
            self.turned.pop(self.drag.id, None)
            self.drag = None
            self.update()
        if self.down:
            self.hold.stop()
            self.dev.release(self.down.id)
            self.down = None
            self.update()

    def wheelEvent(self, e) -> None:  # noqa: N802
        it = self._hit(e.position())
        if not it:
            return
        if it.kind in ("enc", "pot"):
            self._knob_steps(it, 1 if e.angleDelta().y() > 0 else -1)
        self.update()

    def _turn(self, it: Item, d: int) -> None:
        self.dev.turn(it.id, d)
        self.turned[it.id] = d

    def _long(self) -> None:
        if self.down:
            self.long_sent = True
            self.dev._event(self.down.id, m.KIND_BUTTON, 2)
            self.update()

    def _tick(self) -> None:
        if self.turned and not self.down and not self.drag and time.monotonic() % 0.5 < 0.04:
            self.turned.clear()
        for page, u in self.dev.display.items():          # ease the knob toward its target
            if u.widget == m.W_KNOB:
                cur = self.cur.get(page, float(u.pos))
                self.cur[page] = cur + (u.pos - cur) * 0.35 if abs(u.pos - cur) > 0.5 else float(u.pos)
        self.update()

    def focus_page(self) -> Optional[int]:
        """The page shown big: the one just operated, for FOCUS_S seconds."""
        d = self.dev
        if d.focus_page is None or time.monotonic() - d.focus_at > FOCUS_S:
            return None
        u = d.display.get(d.focus_page)
        return d.focus_page if u and u.widget and not (u.flags & 2) else None

    # ---- painting ----------------------------------------------------------------------------
    def paintEvent(self, _e) -> None:  # noqa: N802
        p = QPainter(self)
        p.setRenderHint(QPainter.RenderHint.Antialiasing)
        p.fillRect(self.rect(), QColor("#0c0c0e"))
        s = self._scale()
        p.translate((self.width() - W * s) / 2, (self.height() - H * s) / 2)
        p.scale(s, s)
        p.setPen(QPen(QColor("#2e2e33"), 2))
        p.setBrush(QColor("#151518"))
        p.drawRoundedRect(QRectF(2, 2, W - 4, H - 4), 34, 34)               # black body
        p.setPen(Qt.PenStyle.NoPen)
        p.setBrush(QColor(PLATE))
        p.drawRoundedRect(QRectF(466, 148, 338, 116), 14, 14)               # button block plate
        p.drawRoundedRect(QRectF(38, 224, 140, 40), 10, 10)                 # OCT plate
        p.drawRoundedRect(QRectF(34, 292, 800, 200), 30, 30)                # keyboard plate
        for it in self.items:
            self._draw_item(p, it)
        self._draw_screen(p)

    def _font(self, px: float, bold: bool = False) -> QFont:
        f = QFont("Segoe UI")
        f.setPixelSize(int(px))
        f.setBold(bold)
        return f

    def _draw_item(self, p: QPainter, it: Item) -> None:
        held = self.down is it
        r = it.rect
        if it.kind in ("enc", "pot"):
            c = r.center()
            hot = it.id in self.turned
            p.setPen(QPen(QColor(PLATE if hot else "#3a3a40"), 3))
            p.setBrush(QColor("#08080a"))
            p.drawEllipse(c, 21, 21)
            ang = math.radians(-90 + ((self.master / 127) * 270 - 135 if it.kind == "pot" else 0))
            p.setPen(QPen(QColor("#ddd"), 2.5))
            p.drawLine(c, QPointF(c.x() + 15 * math.cos(ang), c.y() + 15 * math.sin(ang)))
            p.setPen(QColor("#e6e6ea"))
            p.setFont(self._font(11))
            p.drawText(QRectF(c.x() - 50, r.top() - 17, 100, 14), Qt.AlignmentFlag.AlignCenter, it.label)
            return
        if it.kind == "key":
            # this unit's keys are all one mint colour (upper and lower row alike); a held key lights up
            upper = it.rect.top() < 380
            p.setPen(QPen(QColor("#2f7a68"), 1.5))
            p.setBrush(QColor(KEY_LIT if held else KEY_MINT))
            p.drawRoundedRect(r, 14, 14)
            slot = QRectF(r.center().x() - 3, r.top() + 14, 6, 26 if upper else r.height() - 28)
            p.setBrush(QColor(INK))
            p.setPen(Qt.PenStyle.NoPen)
            p.drawRoundedRect(slot, 3, 3)
            if it.label:
                p.setPen(QColor(INK))
                p.setFont(self._font(10, True))
                p.drawText(QRectF(r.left(), r.bottom() - 18, r.width(), 14), Qt.AlignmentFlag.AlignCenter, it.label)
            return
        p.setPen(QPen(QColor("#2f7a68"), 1.5))
        p.setBrush(QColor(KEY_LIT if held else KEY_MINT))
        p.drawRoundedRect(r, 8, 8)
        p.setPen(QColor(INK))
        p.setFont(self._font(11, True))
        p.drawText(r, Qt.AlignmentFlag.AlignCenter, it.label)

    def _draw_screen(self, p: QPainter) -> None:
        box = QRectF(226, 41, 202, 203)
        p.setPen(QPen(QColor("#666"), 2))
        p.setBrush(QColor("#000"))
        p.drawRoundedRect(box, 14, 14)
        linked = self.dev.session_id is not None
        p.setFont(self._font(13, True))
        p.setPen(QColor(LIME_LIGHT))
        p.drawText(QRectF(box.left() + 10, box.top() + 4, 100, 18), Qt.AlignmentFlag.AlignLeft, "DCS-FM1")
        p.setFont(self._font(10))
        p.setPen(QColor(LIME if linked else LIME_LABEL))
        p.drawText(QRectF(box.right() - 90, box.top() + 6, 82, 16), Qt.AlignmentFlag.AlignRight,
                   "LINK" if linked else "WAITING")
        fp = self.focus_page()
        if fp is not None:
            self._draw_focus(p, box, self.dev.display[fp], linked)
            return
        rh = 20.0
        for r in range(8):
            u = self.dev.display.get(r)
            y = box.top() + 26 + r * rh
            p.setPen(QPen(QColor("#0c1606"), 1))
            p.drawLine(QPointF(box.left() + 8, y + rh - 1), QPointF(box.right() - 8, y + rh - 1))
            if not u or u.flags & 2:
                continue
            stale = bool(u.flags & 1) or not linked
            p.setFont(self._font(9))
            p.setPen(QColor(LIME_LABEL))
            p.drawText(QRectF(box.left() + 8, y, 100, rh - 2), Qt.AlignmentFlag.AlignVCenter, u.label.upper())
            p.setFont(self._font(13, True))
            p.setPen(QColor(LIME_DIM if stale else LIME))
            txt = u.value.upper() + (" " + u.unit if u.unit else "")
            p.drawText(QRectF(box.right() - 112, y, 104, rh - 2),
                       Qt.AlignmentFlag.AlignVCenter | Qt.AlignmentFlag.AlignRight, txt)

    # ---- the big, glanceable views ---------------------------------------------------------------
    def _draw_focus(self, p: QPainter, box: QRectF, u: m.DisplayUpdate, linked: bool) -> None:
        stale = bool(u.flags & 1) or not linked
        cx, top = box.center().x(), box.top()
        if u.widget == m.W_KNOB:
            self._draw_knob(p, QPointF(cx, top + 76), 48, self.cur.get(u.page, u.pos) / 255.0, stale)
            p.setFont(self._font(30, True))
            p.setPen(QColor(LIME_DIM if stale else LIME))
            txt = u.value.upper() + (u.unit if u.unit and len(u.unit) == 1 else "")
            p.drawText(QRectF(box.left(), top + 128, box.width(), 34), Qt.AlignmentFlag.AlignCenter, txt)
            p.setFont(self._font(17, True))
            p.setPen(QColor(LIME_LIGHT))
            p.drawText(QRectF(box.left() + 4, top + 162, box.width() - 8, 36),
                       Qt.AlignmentFlag.AlignCenter | Qt.TextFlag.TextWordWrap, u.label.upper())
            return
        # button
        lit = bool(u.pos) and not stale
        r = QRectF(cx - 70, top + 34, 140, 84)
        p.setPen(QPen(QColor(LIME_LIGHT if lit else LIME_LABEL), 4))
        p.setBrush(LIME_C if lit else LIME_OFF)
        p.drawRoundedRect(r, 18, 18)
        p.setFont(self._font(34, True))
        p.setPen(QColor("#0a1405" if lit else LIME_LABEL))
        word = ("ON" if u.pos else "OFF") if u.mode == m.MODE_TOGGLE else ("PRESS" if u.pos else "READY")
        if stale:
            word = "----"
        p.drawText(r, Qt.AlignmentFlag.AlignCenter, word)
        tag = QRectF(cx - 44, top + 126, 88, 20)                       # CLICK / TOGGLE pill
        p.setPen(QPen(QColor(LIME_LABEL), 1.5))
        p.setBrush(QColor("#0c1606"))
        p.drawRoundedRect(tag, 10, 10)
        p.setFont(self._font(12, True))
        p.setPen(QColor(LIME_LIGHT))
        p.drawText(tag, Qt.AlignmentFlag.AlignCenter, "TOGGLE" if u.mode == m.MODE_TOGGLE else "CLICK")
        p.setFont(self._font(17, True))
        p.setPen(QColor(LIME))
        p.drawText(QRectF(box.left() + 4, top + 154, box.width() - 8, 44),
                   Qt.AlignmentFlag.AlignCenter | Qt.TextFlag.TextWordWrap, u.label.upper())

    def _draw_knob(self, p: QPainter, c: QPointF, r: float, frac: float, stale: bool) -> None:
        frac = max(0.0, min(1.0, frac))
        p.setBrush(Qt.BrushStyle.NoBrush)
        arc = QRectF(c.x() - r, c.y() - r, 2 * r, 2 * r)
        p.setPen(QPen(QColor(LIME_TRACK), 9, Qt.PenStyle.SolidLine, Qt.PenCapStyle.RoundCap))
        p.drawArc(arc, 225 * 16, -270 * 16)                               # empty track
        p.setPen(QPen(QColor(LIME_DIM if stale else LIME), 9, Qt.PenStyle.SolidLine, Qt.PenCapStyle.RoundCap))
        if frac > 0:
            p.drawArc(arc, 225 * 16, int(-270 * frac * 16))               # filled part
        p.setPen(QPen(QColor("#0c1606"), 1))
        p.setBrush(QColor("#000"))
        p.drawEllipse(c, r - 14, r - 14)                                   # knob cap
        th = math.radians(-135 + 270 * frac)
        tip = QPointF(c.x() + (r - 18) * math.sin(th), c.y() - (r - 18) * math.cos(th))
        mid = QPointF(c.x() + 8 * math.sin(th), c.y() - 8 * math.cos(th))
        p.setPen(QPen(QColor(LIME_LABEL if stale else LIME_LIGHT), 5, Qt.PenStyle.SolidLine, Qt.PenCapStyle.RoundCap))
        p.drawLine(mid, tip)                                               # the pointer
