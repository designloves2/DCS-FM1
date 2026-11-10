"""Mapping engine: RUN/STOP gate, input -> DCS-BIOS command, state -> display.

Safety defaults (spec 6.4/6.5, 10.3): no command is sent while STOPPED, before
the first export frame (state sync), or if it cannot be validated against the
catalog; send failures are counted, never reported as success.
"""
from __future__ import annotations

import logging
import time
from typing import Callable, Dict, List, Optional, Tuple

from . import messages as m
from .dcsbios.catalog import Catalog
from .dcsbios.export import StateCache
from .dcsbios.transport import CommandError, build_command
from .mapping import Action, Mapping, Profile, ResolveError, resolve, validate

log = logging.getLogger(__name__)
MAX_FIXED_STEPS_PER_EVENT = 8
STALE_TEXT = "----"
FLAG_STALE, FLAG_BLANK = 1, 2  # DISPLAY_UPDATE flags

SendDatagram = Callable[[bytes], bool]
ShowFn = Callable[[str, m.DisplayUpdate], None]
FocusFn = Callable[[str, int], None]
KNOB_STEP = 0.05                 # virtual knob travel per click when the control has no output
PERCENT_ABOVE = 1000             # outputs with a bigger range are shown as percent


class MappingEngine:
    def __init__(self, profile: Profile, catalog: Catalog, send: SendDatagram,
                 cache: Optional[StateCache] = None, show: Optional[ShowFn] = None,
                 focus: Optional[FocusFn] = None,
                 allow_before_sync: bool = False,
                 clock: Callable[[], float] = time.monotonic,
                 pot_interval_s: float = 0.033, rate_per_s: float = 300.0,
                 burst: int = 60) -> None:
        self.clock = clock
        self.pot_interval_s = pot_interval_s
        self.rate_per_s, self.burst = rate_per_s, burst
        self._tokens, self._tok_t = float(burst), clock()
        self.throttled = 0
        self._pot_last: Dict[Tuple[str, str], float] = {}
        self._pot_pending: Dict[Tuple[str, str], Tuple[object, object, int]] = {}
        self.profile = profile
        self.catalog = catalog
        self._send = send
        self.cache = cache
        self._show = show
        self._focus = focus
        self._held: set = set()                 # (dev, mapping_id) buttons currently down
        self._vpos: Dict[Tuple[str, str], float] = {}   # knob/toggle state for controls without an output
        self._lastpos: Dict[Tuple[str, int], int] = {}
        self.allow_before_sync = allow_before_sync
        self.running = False
        self.offline: set = set()
        self.sent = 0
        self.rejected = 0
        self.blocked = 0
        self._index: Dict[Tuple[str, str, int], Mapping] = {}
        self._cycle: Dict[Tuple[str, str], int] = {}
        self._last_shown: Dict[Tuple[str, int], m.DisplayUpdate] = {}
        self.log: List[str] = []
        self._touched: Dict[Tuple[str, str], float] = {}
        self._baseline: Dict[Tuple[str, str], str] = {}
        self._changed: set = set()

    # ---- RUN / STOP -----------------------------------------------------------
    def run(self, connected: Optional[set] = None) -> List[str]:
        errs = validate(self.profile, self.catalog, connected)
        if errs:
            self.running = False
            return errs
        self._index = {(d.device_id, mp.input_type, mp.input_id): mp
                       for d in self.profile.devices for mp in d.mappings}
        self._last_shown.clear()
        self._baseline.clear()
        self._changed.clear()
        self._touched.clear()
        self.running = True
        return []

    def stop(self) -> None:
        self.running = False

    def set_offline(self, device_id: str, offline: bool) -> None:
        """Offline devices get no input handling and no display traffic (spec 10.1)."""
        if offline:
            self.offline.add(device_id)
        else:
            self.offline.discard(device_id)
            for k in [k for k in self._last_shown if k[0] == device_id]:
                del self._last_shown[k]  # repaint everything on reconnect

    def synced(self) -> bool:
        if self.allow_before_sync or self.cache is None:
            return True
        return self.cache.decoder.frames > 0

    # ---- input -------------------------------------------------------------------
    def on_input(self, device_id: str, ev: m.InputEvent) -> int:
        """Returns the number of datagrams sent for this event."""
        if not self.running:
            self.blocked += 1
            return 0
        if device_id in self.offline:
            self.blocked += 1
            return 0
        if not self.synced():
            self.blocked += 1
            self._note(f"{device_id}: input ignored, DCS-BIOS not synced")
            return 0
        itype = {m.KIND_BUTTON: "button", m.KIND_ENCODER: "encoder",
                 m.KIND_POT: "pot"}.get(ev.kind)
        mp = self._index.get((device_id, itype or "", ev.input_id))
        if mp is None:
            return 0
        ctrl = self.catalog.controls[mp.control_id]
        self._touched[(device_id, mp.mapping_id)] = self.clock()
        self._track(device_id, mp, itype, ev)
        try:
            if itype == "encoder":
                return self._encoder(device_id, mp, ctrl, ev.value)
            if itype == "button":
                act = {1: mp.press, 0: mp.release, 2: mp.long_press}.get(ev.value)
                return self._do(device_id, mp, ctrl, act, 1) if act else 0
            return self._pot(device_id, mp, ctrl, ev.value)
        except (ResolveError, CommandError) as e:
            self.rejected += 1
            self._note(f"{mp.mapping_id}: rejected: {e}")
            return 0

    def _take_token(self) -> bool:
        """Token bucket for continuous inputs. Button press/release/long-press
        never go through it: dropping a RELEASE could leave a switch stuck."""
        now = self.clock()
        self._tokens = min(self.burst, self._tokens + (now - self._tok_t) * self.rate_per_s)
        self._tok_t = now
        if self._tokens < 1:
            self.throttled += 1
            return False
        self._tokens -= 1
        return True

    def _track(self, dev: str, mp, itype: str, ev) -> None:
        """Local state for the big display widgets, and the FOCUS request."""
        key = (dev, mp.mapping_id)
        if itype == "button":
            if ev.value == 1:
                self._held.add(key)
                if mp.press and mp.press.action == "TOGGLE":
                    self._vpos[key] = 0.0 if self._vpos.get(key, 0.0) >= 0.5 else 1.0
            elif ev.value == 0:
                self._held.discard(key)
        elif itype == "encoder" and ev.value:
            d = 1 if (ev.value > 0) != mp.invert else -1
            self._vpos[key] = max(0.0, min(1.0, self._vpos.get(key, 0.0) + d * KNOB_STEP * abs(ev.value)))
        elif itype == "pot":
            self._vpos[key] = max(0, min(127, ev.value)) / 127
        if self._focus and mp.display.enabled and not (itype == "button" and ev.value == 2):
            self._focus(dev, mp.display.page)

    def _encoder(self, dev, mp, ctrl, delta: int) -> int:
        if delta == 0:
            return 0
        if not self._take_token():
            return 0
        cw = (delta > 0) != mp.invert
        act = mp.clockwise if cw else mp.counterclockwise
        return self._do(dev, mp, ctrl, act, abs(delta)) if act else 0

    def _do(self, dev, mp, ctrl, act: Action, count: int) -> int:
        if act.action == "CYCLE":
            key = (dev, mp.mapping_id)
            i = self._cycle.get(key, -1) + 1
            i %= len(act.values)
            self._cycle[key] = i
            iface, arg = "set_state", act.values[i]
            return self._emit(ctrl, iface, arg)
        iface, arg = resolve(ctrl, act, count)
        if iface == "fixed_step":
            n = min(count, MAX_FIXED_STEPS_PER_EVENT)
            return sum(self._emit(ctrl, iface, arg) for _ in range(n))
        return self._emit(ctrl, iface, arg)

    def _pot(self, dev, mp, ctrl, value: int) -> int:
        """Pots stream values; send at most one per pot_interval_s and keep the
        newest in a pending slot that flush_pending() delivers later."""
        key = (dev, mp.mapping_id)
        now = self.clock()
        if now - self._pot_last.get(key, -1e9) < self.pot_interval_s:
            self._pot_pending[key] = (mp, ctrl, value)
            self.throttled += 1
            return 0
        self._pot_pending.pop(key, None)
        self._pot_last[key] = now
        return self._send_pot(mp, ctrl, value)

    def _send_pot(self, mp, ctrl, value: int) -> int:
        sm = next(i for i in ctrl.inputs if i.interface == "set_state")
        v = max(0, min(127, value))
        if mp.invert:
            v = 127 - v
        return self._emit(ctrl, "set_state", round(v / 127 * (sm.max_value or 0)))

    def flush_pending(self) -> int:
        """Deliver the latest throttled pot values once their interval elapsed."""
        if not self.running:
            self._pot_pending.clear()
            return 0
        now, n = self.clock(), 0
        for key, (mp, ctrl, value) in list(self._pot_pending.items()):
            if key[0] in self.offline:
                del self._pot_pending[key]
            elif now - self._pot_last.get(key, -1e9) >= self.pot_interval_s:
                del self._pot_pending[key]
                self._pot_last[key] = now
                try:
                    n += self._send_pot(mp, ctrl, value)
                except CommandError as e:
                    self.rejected += 1
                    self._note(f"{mp.mapping_id}: rejected: {e}")
        return n

    def _emit(self, ctrl, iface: str, arg) -> int:
        dg = build_command(ctrl, iface, arg)
        if self._send(dg):
            self.sent += 1
            return 1
        self._note(f"{ctrl.identifier}: send failed")
        return 0

    # ---- display -----------------------------------------------------------------
    def refresh_displays(self) -> int:
        """Send DISPLAY_UPDATE for entries whose content changed. Stale values are
        shown as STALE_TEXT with flag bit0 set, never as the last known value."""
        if not (self.running and self._show):
            return 0
        n = 0
        for dev in self.profile.devices:
            if dev.device_id in self.offline:
                continue
            for mp in dev.mappings:
                cfg = mp.display
                if not cfg.enabled:
                    continue
                ctrl = self.catalog.controls[mp.control_id]
                value, flags = self._value_text(ctrl)
                widget, pos, mode, unit = self._widget(dev.device_id, mp, ctrl, value, flags)
                if widget and not (flags & FLAG_STALE) and ctrl.outputs and ctrl.outputs[0].type == "integer":
                    value, unit = self._shown_value(ctrl, mp, value)
                if not self._visible(dev.device_id, mp, value):
                    value, flags = "", FLAG_BLANK
                upd = m.DisplayUpdate(
                    cfg.page,
                    (cfg.label or mp.control_id) if cfg.show_label else "",
                    value if cfg.show_value else "",
                    (cfg.unit or unit) if cfg.show_unit else "", flags, widget, pos, mode)
                key = (dev.device_id, cfg.page)
                if self._last_shown.get(key) != upd:
                    self._last_shown[key] = upd
                    self._show(dev.device_id, upd)
                    n += 1
        return n

    def _raw(self, ctrl) -> Optional[Tuple[int, int]]:
        """(value, max) of the control's first integer output, None when stale / no output."""
        if self.cache is None or not ctrl.outputs or ctrl.outputs[0].type != "integer":
            return None
        v = self.cache.get(ctrl.outputs[0])
        return None if v is None else (v, ctrl.outputs[0].max_value or 1)

    def _widget(self, dev: str, mp, ctrl, value: str, flags: int):
        """(widget, pos, mode, unit) for the big view of this mapping."""
        key = (dev, mp.mapping_id)
        cfg = mp.display
        kind = {"encoder": m.W_KNOB, "pot": m.W_KNOB, "button": m.W_BUTTON}[mp.input_type]
        if cfg.widget == "text":
            return m.W_TEXT, 0, 0, ""
        raw = self._raw(ctrl)
        if kind == m.W_KNOB:
            if raw:
                pos = round(255 * min(raw[0], raw[1]) / raw[1])
            elif ctrl.outputs and ctrl.outputs[0].type == "integer":     # output exists but is stale
                pos = self._lastpos.get((dev, cfg.page), 0)
            else:
                pos = round(255 * self._vpos.get(key, 0.0))
            self._lastpos[(dev, cfg.page)] = pos
            return m.W_KNOB, pos, 0, ""
        toggle = bool(mp.press and mp.press.action == "TOGGLE")
        if toggle:
            lit = (raw[0] > 0) if raw else self._vpos.get(key, 0.0) >= 0.5
        else:
            lit = key in self._held or bool(raw and raw[0] > 0)
        return m.W_BUTTON, 1 if lit else 0, m.MODE_TOGGLE if toggle else m.MODE_CLICK, ""

    def _shown_value(self, ctrl, mp, value: str) -> Tuple[str, str]:
        """Pilot-friendly (text, unit): percent for the 0..65535 style ranges."""
        raw = self._raw(ctrl)
        if not raw:
            return value, ""
        if mp.input_type == "button":
            return ("ON" if raw[0] > 0 else "OFF"), ""
        if raw[1] >= PERCENT_ABOVE:
            return str(round(100 * raw[0] / raw[1])), "%"
        return str(raw[0]), ""

    def _visible(self, dev: str, mp, value: str) -> bool:
        """Display modes (spec 9.3): always / on_input (timed) / on_change."""
        cfg = mp.display
        key = (dev, mp.mapping_id)
        if cfg.mode == "on_input":
            t = self._touched.get(key)
            return t is not None and self.clock() - t <= cfg.hold_s
        if cfg.mode == "on_change":
            if key in self._changed:
                return True
            base = self._baseline.setdefault(key, value)
            if value != base and value != STALE_TEXT:
                self._changed.add(key)
                return True
            return False
        return True

    def _value_text(self, ctrl) -> Tuple[str, int]:
        if self.cache is None or not ctrl.outputs:
            return STALE_TEXT, 1
        v = self.cache.get(ctrl.outputs[0])
        return (STALE_TEXT, 1) if v is None else (str(v), 0)

    def _note(self, s: str) -> None:
        log.warning(s)
        self.log.append(s)
        del self.log[:-200]
