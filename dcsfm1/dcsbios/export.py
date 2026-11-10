"""DCS-BIOS export stream decoder and state cache (spec 6.2).

Stream format (developerguide.adoc): frames start with 0x55 0x55 0x55 0x55,
followed by writes ``<addr u16 LE> <len u16 LE> <data>``; addr/len are even.
String values are applied only at the next frame sync.
"""
from __future__ import annotations

import time
from typing import Callable, Dict, List, Optional

from .catalog import OutputSpec

SYNC = b"\x55\x55\x55\x55"
STATE_SIZE = 0x10000


class ExportDecoder:
    """Incremental parser; feed arbitrary byte chunks (UDP datagrams)."""

    def __init__(self) -> None:
        self.state = bytearray(STATE_SIZE)
        self.frames = 0
        self.last_frame_time: Optional[float] = None
        self.dropped_bytes = 0
        self._sync_run = 0
        # 0 addr_lo, 1 addr_hi, 2 len_lo, 3 len_hi, 4 data
        self._st = 0
        self._addr = 0
        self._len = 0
        self._synced = False
        self._buf_start = 0
        self._buf = bytearray()
        self._on_frame: List[Callable[[], None]] = []
        self._on_write: List[Callable[[int, int], None]] = []

    def on_frame(self, cb: Callable[[], None]) -> None:
        self._on_frame.append(cb)

    def on_write(self, cb: Callable[[int, int], None]) -> None:
        """cb(start_address, length) for each applied write (at frame sync)."""
        self._on_write.append(cb)

    def reset(self) -> None:
        """Call after a stream gap (lost packets): resync on next 0x55*4."""
        self._synced = False
        self._sync_run = 0
        self._st = 0

    def feed(self, data: bytes) -> None:
        for b in data:
            if b == 0x55:
                self._sync_run += 1
                if self._sync_run == 4:
                    self._frame_sync()
                    continue
            else:
                self._sync_run = 0
            if not self._synced:
                self.dropped_bytes += 1
                continue
            self._byte(b)

    def _frame_sync(self) -> None:
        if not self._synced:
            self.dropped_bytes -= 3  # leading 0x55s were counted before sync was known
        self._synced = True
        self._st = 0
        self._sync_run = 0
        self.frames += 1
        self.last_frame_time = time.monotonic()
        for cb in self._on_frame:
            cb()

    def _byte(self, b: int) -> None:
        st = self._st
        if st == 0:
            self._addr = b
            self._st = 1
        elif st == 1:
            self._addr |= b << 8
            self._st = 2
        elif st == 2:
            self._len = b
            self._st = 3
        elif st == 3:
            self._len |= b << 8
            self._st = 4 if self._len else 0
            self._buf_start = self._addr
            self._buf = bytearray()
        else:
            self._buf.append(b)
            if len(self._buf) >= self._len:
                self._commit(self._buf_start, bytes(self._buf))
                self._st = 0

    def _commit(self, addr: int, data: bytes) -> None:
        end = addr + len(data)
        if end > STATE_SIZE:
            self.dropped_bytes += len(data)
            return
        self.state[addr:end] = data
        for cb in self._on_write:
            cb(addr, len(data))

    # ---- reading values -------------------------------------------------
    def read_int(self, out: OutputSpec) -> int:
        lo = self.state[out.address]
        hi = self.state[out.address + 1]
        return (((hi << 8) | lo) & out.mask) >> out.shift_by

    def read_string(self, out: OutputSpec) -> str:
        n = out.max_length or 0
        raw = bytes(self.state[out.address:out.address + n])
        return raw.split(b"\x00", 1)[0].decode("ascii", "replace").rstrip()


class StateCache:
    """Tracks freshness so stale values are never shown as current (spec 6.2)."""

    def __init__(self, decoder: ExportDecoder, stale_after_s: float = 2.0) -> None:
        self.decoder = decoder
        self.stale_after_s = stale_after_s

    def is_stale(self, now: Optional[float] = None) -> bool:
        t = self.decoder.last_frame_time
        if t is None:
            return True
        return ((now if now is not None else time.monotonic()) - t) > self.stale_after_s

    def get(self, out: OutputSpec, now: Optional[float] = None):
        """Return value, or None when stale / never synced."""
        if self.is_stale(now):
            return None
        return self.decoder.read_string(out) if out.type == "string" \
            else self.decoder.read_int(out)
