"""Firmware <-> Mapper SysEx frame codec (spec 7.1, ADR-012).

Wire format (all bytes between F0 and F7 are 7-bit clean):

    F0 7D 44 43 53 <type> <len_lo7> <len_hi7> <packed(payload + crc8)> F7

* ``len`` = raw payload length (0..512), 14 bits split into two 7-bit bytes.
* CRC-8 (poly 0x07, init 0, no reflection) over: type, len_lo, len_hi (as raw
  bytes of the 14-bit value, little-endian) and the raw payload.
* ``packed`` = 7-bit packing of (payload + crc8): per group of up to 7 raw
  bytes, one MSB byte (bit i = bit 7 of byte i) followed by the low 7 bits.
"""
from __future__ import annotations

from typing import Optional, Tuple

HEADER = bytes([0xF0, 0x7D, 0x44, 0x43, 0x53])
EOX = 0xF7
MAX_PAYLOAD = 512


class FrameError(ValueError):
    pass


def crc8(data: bytes, poly: int = 0x07) -> int:
    crc = 0
    for b in data:
        crc ^= b
        for _ in range(8):
            crc = ((crc << 1) ^ poly) & 0xFF if crc & 0x80 else (crc << 1) & 0xFF
    return crc


def pack7(raw: bytes) -> bytes:
    out = bytearray()
    for i in range(0, len(raw), 7):
        grp = raw[i:i + 7]
        msb = 0
        for j, b in enumerate(grp):
            msb |= (b >> 7) << j
        out.append(msb)
        out.extend(b & 0x7F for b in grp)
    return bytes(out)


def packed_len(n: int) -> int:
    return n + (n + 6) // 7


def unpack7(packed: bytes) -> bytes:
    out = bytearray()
    i = 0
    while i < len(packed):
        msb = packed[i]
        grp = packed[i + 1:i + 8]
        if not grp:
            raise FrameError("dangling MSB byte")
        for j, b in enumerate(grp):
            out.append(b | (((msb >> j) & 1) << 7))
        i += 1 + len(grp)
    return bytes(out)


def encode(msg_type: int, payload: bytes = b"") -> bytes:
    if not 0 <= msg_type < 0x80:
        raise FrameError("type must be 7-bit")
    n = len(payload)
    if n > MAX_PAYLOAD:
        raise FrameError(f"payload {n} > {MAX_PAYLOAD}")
    lo, hi = n & 0x7F, n >> 7
    crc = crc8(bytes([msg_type, lo, hi]) + payload)
    return (HEADER + bytes([msg_type, lo, hi])
            + pack7(payload + bytes([crc])) + bytes([EOX]))


def decode(frame: bytes) -> Tuple[int, bytes]:
    """Decode one complete frame. Raises FrameError on any defect."""
    if len(frame) < len(HEADER) + 4 or frame[:5] != HEADER or frame[-1] != EOX:
        raise FrameError("bad header/terminator")
    if any(b & 0x80 for b in frame[1:-1]):
        raise FrameError("non-7-bit byte inside frame")
    msg_type, lo, hi = frame[5], frame[6], frame[7]
    n = lo | (hi << 7)
    if n > MAX_PAYLOAD:
        raise FrameError("length too large")
    body = frame[8:-1]
    if len(body) != packed_len(n + 1):
        raise FrameError("length mismatch")
    raw = unpack7(body)
    payload, crc = raw[:-1], raw[-1]
    if crc8(bytes([msg_type, lo, hi]) + payload) != crc:
        raise FrameError("crc mismatch")
    return msg_type, payload


class FrameParser:
    """Stream parser: feed SysEx bytes, get (type, payload) for valid frames.

    Invalid frames are discarded and counted (spec 7.2)."""

    def __init__(self) -> None:
        self._buf = bytearray()
        self.crc_errors = 0
        self.bad_frames = 0

    def feed(self, data: bytes):
        for b in data:
            if b == 0xF0:
                if self._buf:
                    self.bad_frames += 1
                self._buf = bytearray([b])
            elif not self._buf:
                continue
            else:
                self._buf.append(b)
                if b == EOX:
                    frame, self._buf = bytes(self._buf), bytearray()
                    try:
                        yield decode(frame)
                    except FrameError as e:
                        if "crc" in str(e):
                            self.crc_errors += 1
                        else:
                            self.bad_frames += 1
                elif len(self._buf) > 8 + packed_len(MAX_PAYLOAD + 1) + 1:
                    self._buf = bytearray()
                    self.bad_frames += 1
