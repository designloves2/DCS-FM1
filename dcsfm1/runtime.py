"""Runtime wiring: device links <-> mapping engine <-> DCS-BIOS transport.

Threading: the DCS-BIOS receiver thread feeds the decoder under ``rx.lock``;
``on_input`` and ``tick`` take the same lock before touching decoder state.
"""
from __future__ import annotations

import contextlib
import time
from typing import Callable, Dict, List, Optional, Set

from . import messages as m
from .dcsbios.catalog import Catalog
from .dcsbios.export import ExportDecoder, StateCache
from .dcsbios.transport import CommandSender, ExportReceiver
from .device import DeviceLink, DeviceManager
from .engine import MappingEngine
from .mapping import Profile


class Runtime:
    def __init__(self, profile: Profile, catalog: Catalog, sender: CommandSender,
                 decoder: ExportDecoder, receiver: Optional[ExportReceiver] = None,
                 stale_after_s: float = 2.0,
                 clock: Callable[[], float] = time.monotonic,
                 link_timeout_s: float = 3.0) -> None:
        self.clock = clock
        self.link_timeout_s = link_timeout_s
        self.conflicts: Set[str] = set()
        self._t0 = clock()
        self.learn_hook: Optional[Callable[[str, m.InputEvent], None]] = None
        self.devices = DeviceManager()
        self.receiver = receiver
        self.sender = sender
        self._lock = receiver.lock if receiver else contextlib.nullcontext()
        self.engine = MappingEngine(profile, catalog, sender.send,
                                    StateCache(decoder, stale_after_s), self._show, self._focus)
        self._by_uid: Dict[str, DeviceLink] = {}

    # ---- devices ---------------------------------------------------------------
    def add_port(self, port_index: int, send: Callable[[bytes], None]) -> DeviceLink:
        link = self.devices.add_port(port_index, send, self._on_input)
        link.clock = self.clock
        link.last_rx = self.clock()
        return link

    def connected_uids(self) -> Set[str]:
        return {l.uid for l in self.devices.links if l.uid and not l.closed}

    def _link(self, uid: str) -> Optional[DeviceLink]:
        for l in self.devices.links:
            if l.uid == uid and not l.closed:
                return l
        return None

    def _on_input(self, link: DeviceLink, ev: m.InputEvent) -> None:
        if self.learn_hook and link.uid:
            self.learn_hook(link.uid, ev)
        if link.uid in self.engine.offline:   # it is talking again: re-evaluate now, do not drop this input
            self.check_connections()
        with self._lock:
            self.engine.on_input(link.uid or "", ev)

    def _focus(self, uid: str, page: int) -> None:
        link = self._link(uid)
        if link:
            link.send(m.T_FOCUS, bytes([page & 0xFF]))

    def _show(self, uid: str, upd: m.DisplayUpdate) -> None:
        link = self._link(uid)
        if link:
            link.show(upd)

    # ---- RUN / STOP -----------------------------------------------------------------
    def run(self) -> List[str]:
        """Returns validation errors; empty list means RUN is active."""
        with self._lock:
            errs = self.engine.run(self.connected_uids())
            if not errs:
                self.engine.refresh_displays()
            return errs

    def stop(self) -> None:
        with self._lock:
            self.engine.stop()
        for l in self.devices.links:
            if l.uid and not l.closed:
                l.show(m.DisplayUpdate(0, "STOP", "----", "", flags=1))

    def tick(self) -> int:
        """Call ~10-30 Hz from the app loop: pushes changed/stale values."""
        with self._lock:
            self.engine.flush_pending()
            return self.engine.refresh_displays()

    def check_connections(self) -> List[str]:
        """Detect silent links (no frame within link_timeout_s) and duplicate
        flash_uid conflicts. Affected devices go offline; they return
        automatically when frames resume. Returns human-readable changes."""
        changes: List[str] = []
        now = self.clock()
        hb = m.Heartbeat(int((now - self._t0) * 1000), 0)
        for l in self.devices.links:      # lets the firmware detect a dead Mapper
            if l.hello is not None and not l.closed:
                l.send(m.T_HEARTBEAT, hb.encode())
        live: Dict[str, int] = {}
        for l in self.devices.links:
            if l.uid and not l.closed and now - l.last_rx <= self.link_timeout_s:
                live[l.uid] = live.get(l.uid, 0) + 1
        self.conflicts = {u for u, n in live.items() if n > 1}
        with self._lock:
            for dev in self.engine.profile.devices:
                uid = dev.device_id
                ok = live.get(uid, 0) == 1
                was_off = uid in self.engine.offline
                if not ok and not was_off and self.engine.running:
                    self.engine.set_offline(uid, True)
                    why = "identity conflict" if uid in self.conflicts else "no signal"
                    changes.append(f"{dev.alias or uid}: offline ({why})")
                elif ok and was_off:
                    self.engine.set_offline(uid, False)
                    changes.append(f"{dev.alias or uid}: back online")
        return changes
