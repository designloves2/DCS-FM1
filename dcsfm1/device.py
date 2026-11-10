"""Mapper-side device sessions and the Virtual FM-1 test double (spec 18.2 A).

Both ends talk through byte callbacks, so the same code can later sit on a real
MIDI port. Sessions are keyed by flash_uid (ADR-006), never by port index.
"""
from __future__ import annotations

import logging
import time
from typing import Callable, Dict, List, Optional

from . import messages as m
from . import protocol as p

log = logging.getLogger(__name__)
PROTO_MAJOR, PROTO_MINOR = 1, 0

Send = Callable[[bytes], None]


def plen_ok(pl: bytes) -> bool:
    return len(pl) >= 1


class DeviceLink:
    """Mapper side of one physical device (one port)."""

    def __init__(self, send: Send, on_input: Callable[["DeviceLink", m.InputEvent], None]
                 = lambda d, e: None, session_id: int = 1) -> None:
        self._send = send
        self._on_input = on_input
        self.parser = p.FrameParser()
        self.session_id = session_id
        self.hello: Optional[m.Hello] = None
        self.caps: Optional[m.Capabilities] = None
        self.last_seq: Optional[int] = None
        self.lost_events = 0
        self.last_heartbeat: Optional[m.Heartbeat] = None
        self.last_status: Optional[m.Status] = None
        self.closed = False
        self.clock: Callable[[], float] = time.monotonic
        self.last_rx: float = self.clock()

    @property
    def uid(self) -> Optional[str]:
        return self.hello.flash_uid.hex() if self.hello else None

    def send(self, t: int, payload: bytes = b"") -> None:
        self._send(p.encode(t, payload))

    def feed(self, data: bytes) -> None:
        for t, pl in self.parser.feed(data):
            self.last_rx = self.clock()
            try:
                self._dispatch(t, pl)
            except m.MessageError as e:
                log.warning("bad message type 0x%02X: %s", t, e)

    def _dispatch(self, t: int, pl: bytes) -> None:
        if t == m.T_HELLO:
            h = m.Hello.decode(pl)
            ok = h.proto_major == PROTO_MAJOR
            self.hello = h if ok else None
            self.last_seq = None
            self.send(m.T_HELLO_ACK, m.HelloAck(self.session_id, 0 if ok else 1,
                                                0 if ok else h.proto_major).encode())
            if ok:
                self.send(m.T_GET_CAPS)
        elif t == m.T_CAPS:
            self.caps = m.Capabilities.decode(pl)
        elif self.hello is None:
            log.warning("message 0x%02X before HELLO ignored", t)
        elif t == m.T_INPUT_EVENT:
            ev = m.InputEvent.decode(pl)
            if self.last_seq is not None:
                gap = (ev.sequence - self.last_seq - 1) & 0xFFFF
                if gap and gap < 0x8000:
                    self.lost_events += gap
                    log.warning("input event gap: %d lost", gap)
            self.last_seq = ev.sequence
            self._on_input(self, ev)
        elif t == m.T_HEARTBEAT:
            self.last_heartbeat = m.Heartbeat.decode(pl)
        elif t == m.T_STATUS:
            self.last_status = m.Status.decode(pl)
        elif t == m.T_PING:
            self.send(m.T_PONG, pl)
        elif t == m.T_GOODBYE:
            self.closed = True

    def show(self, upd: m.DisplayUpdate) -> None:
        self.send(m.T_DISPLAY_UPDATE, upd.encode())


class VirtualFM1:
    """Software stand-in for the firmware: HELLO, inputs, display buffer, fault injection."""

    INPUTS = [(i, m.KIND_BUTTON) for i in range(1, 15)] + \
             [(20 + i, m.KIND_ENCODER) for i in range(7)] + [(30, m.KIND_POT)] + \
             [(32 + k, m.KIND_BUTTON) for k in range(27)]  # ids as in firmware/dcs_fm1/app.c

    def __init__(self, send: Send, flash_uid: bytes, jedec: int = 0x856014) -> None:
        self._send = send
        self.flash_uid = flash_uid
        self.jedec = jedec  # diagnostic only; firmware app never writes flash
        self.parser = p.FrameParser()
        self.seq = 0
        self.session_id: Optional[int] = None
        self.display: Dict[int, m.DisplayUpdate] = {}
        self.focus_page: Optional[int] = None
        self.focus_at: float = -1e9              # time.monotonic() of the last FOCUS
        self.drop_next_events = 0  # fault injection
        self.alive = True

    def _tx(self, t: int, payload: bytes = b"") -> None:
        if self.alive:
            self._send(p.encode(t, payload))

    def boot(self) -> None:
        self._tx(m.T_HELLO, m.Hello(1, 0, 0, 1, 1, 0, len(self.INPUTS), 1,
                                    self.flash_uid).encode())

    def feed(self, data: bytes) -> None:
        if not self.alive:
            return
        for t, pl in self.parser.feed(data):
            if t == m.T_HELLO_ACK:
                a = m.HelloAck.decode(pl)
                self.session_id = a.session_id if a.result == 0 else None
            elif t == m.T_HELLO_REQ:
                self.boot()
            elif t == m.T_GET_CAPS:
                self._tx(m.T_CAPS, m.Capabilities(self.INPUTS).encode())
            elif t == m.T_DISPLAY_UPDATE:
                u = m.DisplayUpdate.decode(pl)
                self.display[u.page] = u
            elif t == m.T_FOCUS and plen_ok(pl):
                self.focus_page, self.focus_at = pl[0], time.monotonic()
            elif t == m.T_PING:
                self._tx(m.T_PONG, pl)

    def _event(self, input_id: int, kind: int, value: int) -> None:
        ev = m.InputEvent(input_id, kind, value, self.seq)
        self.seq = (self.seq + 1) & 0xFFFF
        if self.drop_next_events:
            self.drop_next_events -= 1
            return
        self._tx(m.T_INPUT_EVENT, ev.encode())

    def press(self, input_id: int) -> None:
        self._event(input_id, m.KIND_BUTTON, 1)

    def release(self, input_id: int) -> None:
        self._event(input_id, m.KIND_BUTTON, 0)

    def turn(self, input_id: int, delta: int) -> None:
        self._event(input_id, m.KIND_ENCODER, delta)

    def tick_heartbeat(self, now: float, every: float = 1.0) -> None:
        """Call often; sends one HEARTBEAT per `every` seconds once the Mapper accepted us."""
        if self.session_id is None or now - getattr(self, '_hb_at', -1e9) < every:
            return
        self._hb_at = now
        self.heartbeat(int(now * 1000))

    def heartbeat(self, uptime_ms: int) -> None:
        self._tx(m.T_HEARTBEAT, m.Heartbeat(uptime_ms, (self.seq - 1) & 0xFFFF).encode())

    def disconnect(self) -> None:
        self.alive = False


class DeviceManager:
    """Owns all links; resolves identity by flash_uid and detects A/B swaps."""

    def __init__(self) -> None:
        self.links: List[DeviceLink] = []
        self.known: Dict[str, int] = {}  # uid -> port index last seen on
        self.swap_events: List[str] = []

    def add_port(self, port_index: int, send: Send,
                 on_input: Callable[[DeviceLink, m.InputEvent], None]) -> DeviceLink:
        link = DeviceLink(send, on_input, session_id=len(self.links) + 1)
        self.links.append(link)
        orig = link._dispatch

        def dispatch(t: int, pl: bytes, _o=orig, _l=link) -> None:
            _o(t, pl)
            if t == m.T_HELLO and _l.uid:
                prev = self.known.get(_l.uid)
                if prev is not None and prev != port_index:
                    self.swap_events.append(_l.uid)
                self.known[_l.uid] = port_index
        link._dispatch = dispatch  # type: ignore[method-assign]
        return link
