"""Typed payloads for the device protocol (spec 7.4). Frame coding: protocol.py.

Choices not fixed by the spec (document in PROTOCOL_SPEC at P0 freeze):
HELLO_ACK.session_id is u16 LE; PONG is type 0x51; multi-byte ints are LE;
INPUT_EVENT.value is int8; CAPABILITIES ends with display width/height u16 LE.
"""
from __future__ import annotations

import struct
from dataclasses import dataclass
from typing import List, Tuple

T_HELLO, T_HELLO_ACK, T_GET_CAPS, T_CAPS = 0x01, 0x02, 0x03, 0x04
T_HELLO_REQ = 0x05  # Mapper -> Device: send HELLO now (device booted before the Mapper opened the port)
T_INPUT_EVENT = 0x10
T_DISPLAY_UPDATE, T_DISPLAY_BULK = 0x20, 0x21
T_FOCUS = 0x22   # Mapper -> Device: show this page big (the input just operated)
T_HEARTBEAT, T_STATUS, T_PING, T_PONG, T_GOODBYE = 0x30, 0x40, 0x50, 0x51, 0x60

KIND_BUTTON, KIND_ENCODER, KIND_POT = 0, 1, 2
W_TEXT, W_KNOB, W_BUTTON = 0, 1, 2     # DISPLAY_UPDATE widget
MODE_CLICK, MODE_TOGGLE = 0, 1         # button widget mode
LABEL_MAX, VALUE_MAX = 16, 8


class MessageError(ValueError):
    pass


def _need(b: bytes, n: int, what: str) -> None:
    if len(b) < n:
        raise MessageError(f"{what}: need {n} bytes, got {len(b)}")


def ellipsize(s: str, n: int) -> str:
    s = s.encode("ascii", "replace").decode("ascii")
    return s if len(s) <= n else s[: n - 1] + "~"  # '~' marks truncation (ASCII font)


@dataclass
class Hello:
    proto_major: int
    proto_minor: int
    fw_major: int
    fw_minor: int
    model_id: int
    hw_rev: int
    input_count: int
    display_flags: int
    flash_uid: bytes  # 8 bytes; all-zero = unknown

    def encode(self) -> bytes:
        return bytes([self.proto_major, self.proto_minor, self.fw_major, self.fw_minor,
                      self.model_id, self.hw_rev, self.input_count,
                      self.display_flags]) + self.flash_uid.ljust(8, b"\0")[:8]

    @classmethod
    def decode(cls, b: bytes) -> "Hello":
        _need(b, 16, "HELLO")
        return cls(*b[:8], flash_uid=bytes(b[8:16]))


@dataclass
class HelloAck:
    session_id: int
    result: int = 0  # 0 = accept
    reason: int = 0

    def encode(self) -> bytes:
        return struct.pack("<HBB", self.session_id, self.result, self.reason)

    @classmethod
    def decode(cls, b: bytes) -> "HelloAck":
        _need(b, 4, "HELLO_ACK")
        return cls(*struct.unpack("<HBB", b[:4]))


@dataclass
class Capabilities:
    inputs: List[Tuple[int, int]]  # (id, kind)
    width: int = 240
    height: int = 240

    def encode(self) -> bytes:
        body = b"".join(bytes([i, k]) for i, k in self.inputs)
        return bytes([len(self.inputs)]) + body + struct.pack("<HH", self.width, self.height)

    @classmethod
    def decode(cls, b: bytes) -> "Capabilities":
        _need(b, 1, "CAPABILITIES")
        n = b[0]
        _need(b, 1 + 2 * n + 4, "CAPABILITIES")
        ins = [(b[1 + 2 * i], b[2 + 2 * i]) for i in range(n)]
        w, h = struct.unpack("<HH", b[1 + 2 * n:5 + 2 * n])
        return cls(ins, w, h)


@dataclass
class InputEvent:
    input_id: int
    kind: int
    value: int  # button: 1 press / 0 release / 2 long; encoder: signed delta; pot: 0..127
    sequence: int

    def encode(self) -> bytes:
        return struct.pack("<BBbH", self.input_id, self.kind, self.value, self.sequence & 0xFFFF)

    @classmethod
    def decode(cls, b: bytes) -> "InputEvent":
        _need(b, 5, "INPUT_EVENT")
        return cls(*struct.unpack("<BBbH", b[:5]))


@dataclass
class DisplayUpdate:
    page: int
    label: str
    value: str
    unit: str = ""
    flags: int = 0
    widget: int = 0   # W_TEXT / W_KNOB / W_BUTTON (3 trailing bytes, only when not W_TEXT)
    pos: int = 0      # knob position 0..255, button lit 0/1
    mode: int = 0     # button: MODE_CLICK / MODE_TOGGLE

    def encode(self) -> bytes:
        lab = ellipsize(self.label, LABEL_MAX).encode("ascii")
        val = ellipsize(self.value, VALUE_MAX).encode("ascii")
        uni = ellipsize(self.unit, 4).encode("ascii")
        base = (bytes([self.page, self.flags, len(lab)]) + lab
                + bytes([len(val)]) + val + bytes([len(uni)]) + uni)
        if self.widget:
            base += bytes([self.widget, self.pos & 0xFF, self.mode])
        return base

    @classmethod
    def decode(cls, b: bytes) -> "DisplayUpdate":
        _need(b, 3, "DISPLAY_UPDATE")
        page, flags, i = b[0], b[1], 3
        out = []
        for part in range(3):
            if part:
                _need(b, i + 1, "DISPLAY_UPDATE")
                n = b[i]
                i += 1
            else:
                n = b[2]
            _need(b, i + n, "DISPLAY_UPDATE")
            out.append(b[i:i + n].decode("ascii", "replace"))
            i += n
        widget = pos = mode = 0
        if len(b) >= i + 3:                       # optional widget trailer
            widget, pos, mode = b[i], b[i + 1], b[i + 2]
        return cls(page, out[0], out[1], out[2], flags, widget, pos, mode)


@dataclass
class Heartbeat:
    uptime_ms: int
    last_seq: int

    def encode(self) -> bytes:
        return struct.pack("<IH", self.uptime_ms & 0xFFFFFFFF, self.last_seq & 0xFFFF)

    @classmethod
    def decode(cls, b: bytes) -> "Heartbeat":
        _need(b, 6, "HEARTBEAT")
        return cls(*struct.unpack("<IH", b[:6]))


@dataclass
class Status:
    error_code: int
    overflow_count: int = 0

    def encode(self) -> bytes:
        return struct.pack("<BH", self.error_code, self.overflow_count)

    @classmethod
    def decode(cls, b: bytes) -> "Status":
        _need(b, 3, "STATUS")
        return cls(*struct.unpack("<BH", b[:3]))


def encode_nonce(n: int) -> bytes:
    return struct.pack("<I", n & 0xFFFFFFFF)


def decode_nonce(b: bytes) -> int:
    _need(b, 4, "PING/PONG")
    return struct.unpack("<I", b[:4])[0]
