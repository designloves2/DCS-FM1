"""USB-MIDI port adapter (python-rtmidi) for FM-1 devices.

Windows enumerates two identical FM-1 units under the same port name, so ports
are addressed by *index* here and identity is resolved later via HELLO
``flash_uid`` (ADR-006). rtmidi/WinMM input must be polled on the thread that
opened it (see MidiCCMapper notes), so ``poll()`` is meant for a Qt timer.
"""
from __future__ import annotations

import logging
from typing import Callable, List, Optional, Tuple

log = logging.getLogger(__name__)

SYSEX_START, SYSEX_END = 0xF0, 0xF7
NAME_HINT = "FM-1"


def _rtmidi():
    import rtmidi  # imported lazily so the core stays importable without it
    return rtmidi


def list_ports(name_hint: str = NAME_HINT) -> Tuple[List[Tuple[int, str]], List[Tuple[int, str]]]:
    """Returns (inputs, outputs) as [(index, name)] filtered by name_hint."""
    r = _rtmidi()
    mi, mo = r.MidiIn(), r.MidiOut()
    try:
        ins = [(i, n) for i, n in enumerate(mi.get_ports()) if name_hint.lower() in n.lower()]
        outs = [(i, n) for i, n in enumerate(mo.get_ports()) if name_hint.lower() in n.lower()]
    finally:
        mi.delete()
        mo.delete()
    return ins, outs


def pair_ports(ins, outs):
    """Pair inputs with outputs by order of appearance among same-named ports.
    With two identical devices the k-th input pairs with the k-th output; the
    HELLO handshake confirms or refutes this pairing."""
    by_name_i, by_name_o = {}, {}
    for i, n in ins:
        by_name_i.setdefault(_strip_index(n), []).append((i, n))
    for o, n in outs:
        by_name_o.setdefault(_strip_index(n), []).append((o, n))
    pairs = []
    for key, il in by_name_i.items():
        for k, (i, n) in enumerate(il):
            ol = by_name_o.get(key, [])
            if k < len(ol):
                pairs.append((i, ol[k][0], n))
    return pairs


def _strip_index(name: str) -> str:
    """WinMM appends ' 0'/' 1' to port names; compare without it."""
    parts = name.rsplit(" ", 1)
    return parts[0] if len(parts) == 2 and parts[1].isdigit() else name


class MidiPort:
    """One FM-1: an input and an output opened together.

    ``on_bytes`` receives raw SysEx byte chunks (each rtmidi message is one
    complete SysEx message or a fragment); the protocol FrameParser reassembles.
    """

    def __init__(self, in_index: int, out_index: int, name: str,
                 on_bytes: Callable[[bytes], None]) -> None:
        self.name = name
        self.in_index, self.out_index = in_index, out_index
        self.on_bytes = on_bytes
        self._in = None
        self._out = None
        self.tx_errors = 0

    def open(self) -> None:
        r = _rtmidi()
        self._in = r.MidiIn()
        self._in.ignore_types(sysex=False, timing=True, active_sense=True)
        self._in.open_port(self.in_index)
        self._out = r.MidiOut()
        self._out.open_port(self.out_index)

    def poll(self) -> int:
        """Drain pending input. Returns number of messages handled."""
        n = 0
        while self._in is not None:
            msg = self._in.get_message()
            if not msg:
                break
            data, _dt = msg
            if data and data[0] == SYSEX_START or (data and data[-1] == SYSEX_END) \
                    or (data and all(b < 0x80 for b in data)):
                self.on_bytes(bytes(data))
            n += 1
        return n

    def send(self, data: bytes) -> None:
        if self._out is None:
            self.tx_errors += 1
            return
        try:
            self._out.send_message(list(data))
        except Exception as e:  # rtmidi raises various backend errors
            self.tx_errors += 1
            log.error("MIDI send failed on %s: %s", self.name, e)

    def close(self) -> None:
        for p in (self._in, self._out):
            if p is not None:
                try:
                    p.close_port()
                    p.delete()
                except Exception:  # best effort on teardown
                    log.exception("closing MIDI port")
        self._in = self._out = None


def open_all(on_bytes_factory: Callable[[int], Callable[[bytes], None]],
             name_hint: str = NAME_HINT) -> List[MidiPort]:
    ins, outs = list_ports(name_hint)
    ports = []
    for idx, (i, o, name) in enumerate(pair_ports(ins, outs)):
        p = MidiPort(i, o, name, on_bytes_factory(idx))
        p.open()
        ports.append(p)
    return ports
