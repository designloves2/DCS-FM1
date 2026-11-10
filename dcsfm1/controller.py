"""Application controller: owns I/O objects and the profile; UI-framework free."""
from __future__ import annotations

import logging
import os
from typing import Callable, List, Optional

from . import messages as m
from . import midiport
from .dcsbios import catalog as cat
from .dcsbios.export import ExportDecoder
from .dcsbios.transport import CommandSender, ExportReceiver
from .device import DeviceLink
from .mapping import (DeviceProfile, Mapping, Profile, default_actions, from_json,
                      to_json)
from .runtime import Runtime

log = logging.getLogger(__name__)
MODULE = "FA-18C_hornet"


class AppController:
    def __init__(self, dcsbios_dir: str = cat.DEFAULT_DCSBIOS_DIR,
                 multicast: bool = True, cmd_port: int = 7778,
                 export_port: int = 5010) -> None:
        self.dcsbios_dir = dcsbios_dir
        self.catalog = cat.load_module(MODULE, dcsbios_dir)
        self.profile = Profile("untitled")
        self.decoder = ExportDecoder()
        self.sender = CommandSender(port=cmd_port)
        self.receiver = ExportReceiver(self.decoder, host="" if multicast else "127.0.0.1",
                                       port=export_port,
                                       group="239.255.50.10" if multicast else None)
        self.rx_error: Optional[str] = None
        self.runtime = Runtime(self.profile, self.catalog, self.sender, self.decoder,
                               self.receiver)
        self.ports: List[midiport.MidiPort] = []
        self.messages: List[str] = []
        self.on_message: Callable[[str], None] = lambda s: None
        self.pending_learn: Optional[tuple] = None  # (uid, input_type, input_id)
        self._learning = False

    # ---- messages ------------------------------------------------------------------
    def note(self, s: str) -> None:
        log.info(s)
        self.messages.append(s)
        self.on_message(s)

    # ---- DCS-BIOS I/O -------------------------------------------------------------
    def start_dcsbios(self) -> bool:
        try:
            self.receiver.start()
            self.note(f"DCS-BIOS export listener on :{self.receiver.bound_port}")
            return True
        except OSError as e:
            self.rx_error = str(e)
            self.note(f"DCS-BIOS listener failed: {e}")
            return False

    def dcsbios_state(self) -> str:
        if self.rx_error:
            return "error"
        if self.decoder.last_frame_time is None:
            return "waiting"
        return "stale" if self.runtime.engine.cache.is_stale() else "live"

    # ---- devices ------------------------------------------------------------------------
    def add_link(self, send: Callable[[bytes], None]) -> DeviceLink:
        link = self.runtime.add_port(len(self.runtime.devices.links), send)
        orig = link._dispatch

        def dispatch(t, pl, _o=orig, _l=link):
            _o(t, pl)
            if t == m.T_HELLO and _l.uid:
                self._device_seen(_l)
        link._dispatch = dispatch  # type: ignore[method-assign]
        return link

    def _device_seen(self, link: DeviceLink) -> None:
        uid = link.uid
        if not any(d.device_id == uid for d in self.profile.devices):
            self.profile.devices.append(DeviceProfile(uid, f"FM-1 {uid[:6]}"))
        self.note(f"device {uid[:8]} connected")

    def scan_ports(self) -> int:
        for p in self.ports:
            p.close()
        self.ports = []
        self.runtime.devices.links.clear()
        try:
            ins, outs = midiport.list_ports()
        except Exception as e:  # rtmidi backend errors
            self.note(f"MIDI scan failed: {e}")
            return 0
        for i, o, name in midiport.pair_ports(ins, outs):
            holder: dict = {}
            port = midiport.MidiPort(i, o, name, lambda b, h=holder: h["link"].feed(b))
            try:
                port.open()
            except Exception as e:
                self.note(f"cannot open {name}: {e}")
                continue
            holder["link"] = self.add_link(port.send)
            self.ports.append(port)
            from . import protocol as p
            port.send(p.encode(m.T_HELLO_REQ))
            self.note(f"opened {name}")
        return len(self.ports)

    def release_ports(self) -> None:
        """Close the FM-1 MIDI ports (another tool, e.g. M-Flasher, needs the unit)."""
        for p in self.ports:
            p.close()
        self.ports = []
        self.runtime.devices.links.clear()

    def poll(self) -> None:
        for p in self.ports:
            p.poll()

    def devices(self) -> List[tuple]:
        """[(uid, alias, state)] for UI."""
        eng = self.runtime.engine
        live = self.runtime.connected_uids()
        out = []
        for d in self.profile.devices:
            st = "offline"
            if d.device_id in live:
                st = "conflict" if d.device_id in self.runtime.conflicts else \
                    ("no signal" if d.device_id in eng.offline else "online")
            out.append((d.device_id, d.alias, st))
        return out

    # ---- mapping edits --------------------------------------------------------------------
    def device_profile(self, uid: str) -> Optional[DeviceProfile]:
        return next((d for d in self.profile.devices if d.device_id == uid), None)

    def start_learn(self, uid: str) -> None:
        self.pending_learn = None
        self._learning = True
        self.runtime.learn_hook = lambda u, ev: self._learn(uid, u, ev)

    def _learn(self, want: str, uid: str, ev: m.InputEvent) -> None:
        if not self._learning or uid != want:
            return
        t = {m.KIND_BUTTON: "button", m.KIND_ENCODER: "encoder", m.KIND_POT: "pot"}.get(ev.kind)
        if t == "button" and ev.value != 1:
            return
        if t:
            self.pending_learn = (uid, t, ev.input_id)
            self._learning = False
            self.runtime.learn_hook = None
            self.note(f"learned {t} {ev.input_id}")

    def assign(self, uid: str, input_type: str, input_id: int, control_id: str) -> Mapping:
        dev = self.device_profile(uid)
        if dev is None:
            raise KeyError(uid)
        ctrl = self.catalog.controls[control_id]
        used = {mp.display.page for mp in dev.mappings if mp.display.enabled}
        page = next(p for p in range(256) if p not in used)
        existing = next((mp for mp in dev.mappings
                         if mp.input_type == input_type and mp.input_id == input_id), None)
        if existing:
            dev.mappings.remove(existing)
            page = existing.display.page
        mp = Mapping(f"{input_type}{input_id}", input_type, input_id, control_id,
                     **default_actions(input_type, ctrl))
        mp.display.page = page
        mp.display.label = control_id[:16]
        dev.mappings.append(mp)
        return mp

    def delete_mapping(self, uid: str, mapping_id: str) -> None:
        dev = self.device_profile(uid)
        if dev:
            dev.mappings[:] = [mp for mp in dev.mappings if mp.mapping_id != mapping_id]

    # ---- profile files -----------------------------------------------------------------------
    def save_profile(self, path: str) -> None:
        with open(path, "w", encoding="utf-8") as f:
            f.write(to_json(self.profile))

    def load_profile(self, path: str) -> None:
        with open(path, encoding="utf-8") as f:
            new = from_json(f.read())
        self.profile.profile_name = new.profile_name
        self.profile.aircraft = new.aircraft
        self.profile.devices[:] = new.devices  # keep identity: runtime/engine share the object

    # ---- run control --------------------------------------------------------------------------
    def run(self) -> List[str]:
        errs = self.runtime.run()
        self.note("RUN" if not errs else f"RUN refused: {len(errs)} problem(s)")
        return errs

    def stop(self) -> None:
        self.runtime.stop()
        self.note("STOP")

    def shutdown(self) -> None:
        self.runtime.stop()
        for p in self.ports:
            p.close()
        self.receiver.stop()
        self.sender.close()
