"""DCS-BIOS UDP transport (spec 6.1, 6.3, 17.5).

* Commands: plain text ``"<IDENT> <ARG>\\n"`` to UDP 127.0.0.1:7778.
* State: binary export stream from multicast 239.255.50.10:5010. The socket
  uses SO_REUSEADDR so UFC/DDI tools can receive the same stream.
"""
from __future__ import annotations

import logging
import socket
import struct
import threading
from typing import Callable, Optional

from .catalog import Control
from .export import ExportDecoder

log = logging.getLogger(__name__)

CMD_HOST, CMD_PORT = "127.0.0.1", 7778
EXPORT_GROUP, EXPORT_PORT = "239.255.50.10", 5010


class CommandError(ValueError):
    pass


def build_command(control: Control, interface: str, arg: str | int) -> bytes:
    """Validate against the catalog definition and build the datagram.

    Nothing is guessed: the interface must exist on the control and numeric
    arguments must respect the control's declared range.
    """
    if interface == "action":
        spec = next((i for i in control.inputs
                     if i.interface == "action" and i.argument == arg), None)
    else:
        spec = next((i for i in control.inputs if i.interface == interface), None)
    if spec is None:
        raise CommandError(f"{control.identifier} has no {interface!r} input"
                           + (f" with argument {arg!r}" if interface == "action" else ""))
    if interface == "set_state":
        if not isinstance(arg, int) or not 0 <= arg <= (spec.max_value or 0):
            raise CommandError(f"set_state value out of range 0..{spec.max_value}: {arg!r}")
        text = str(arg)
    elif interface == "variable_step":
        if not isinstance(arg, int):
            raise CommandError("variable_step needs an int delta")
        mx = spec.max_value or 0
        if abs(arg) > mx:
            raise CommandError(f"variable_step |{arg}| > {mx}")
        text = f"{arg:+d}"
    elif interface == "fixed_step":
        if arg not in ("INC", "DEC"):
            raise CommandError("fixed_step argument must be INC or DEC")
        text = arg
    elif interface == "action":
        text = spec.argument
    else:
        raise CommandError(f"unsupported interface {interface!r}")
    if any(c in text for c in "\r\n"):
        raise CommandError("argument contains newline")
    return f"{control.identifier} {text}\n".encode("ascii")


class CommandSender:
    def __init__(self, host: str = CMD_HOST, port: int = CMD_PORT) -> None:
        self._addr = (host, port)
        self._sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.sent = 0
        self.failed = 0

    def send(self, datagram: bytes) -> bool:
        """Returns False (and counts it) on failure; never reports false success."""
        try:
            self._sock.sendto(datagram, self._addr)
        except OSError as e:
            self.failed += 1
            log.error("DCS-BIOS send failed: %s", e)
            return False
        self.sent += 1
        return True

    def close(self) -> None:
        self._sock.close()


class ExportReceiver:
    """Background thread feeding datagrams into an ExportDecoder.

    ``group=None`` binds a plain unicast socket (used for BIOSConfig unicast
    copies and for tests).
    """

    def __init__(self, decoder: ExportDecoder, host: str = "",
                 port: int = EXPORT_PORT, group: Optional[str] = EXPORT_GROUP,
                 on_error: Optional[Callable[[Exception], None]] = None) -> None:
        self.decoder = decoder
        self.lock = threading.Lock()  # guards decoder access across threads
        self._host, self._port, self._group = host, port, group
        self._on_error = on_error
        self._sock: Optional[socket.socket] = None
        self._thread: Optional[threading.Thread] = None
        self._stop = threading.Event()
        self.packets = 0
        self.bound_port = 0

    def start(self) -> None:
        s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM, socket.IPPROTO_UDP)
        s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        s.bind((self._host, self._port))
        if self._group:
            mreq = struct.pack("4s4s", socket.inet_aton(self._group),
                               socket.inet_aton("0.0.0.0"))
            s.setsockopt(socket.IPPROTO_IP, socket.IP_ADD_MEMBERSHIP, mreq)
        s.settimeout(0.2)
        self.bound_port = s.getsockname()[1]
        self._sock = s
        self._stop.clear()
        self._thread = threading.Thread(target=self._run, name="dcsbios-rx", daemon=True)
        self._thread.start()

    def _run(self) -> None:
        assert self._sock is not None
        while not self._stop.is_set():
            try:
                data, _ = self._sock.recvfrom(4096)
            except socket.timeout:
                continue
            except OSError as e:
                if not self._stop.is_set():
                    log.error("DCS-BIOS receive failed: %s", e)
                    if self._on_error:
                        self._on_error(e)
                return
            self.packets += 1
            with self.lock:
                self.decoder.feed(data)

    def stop(self) -> None:
        self._stop.set()
        if self._thread:
            self._thread.join(timeout=2)
            self._thread = None
        if self._sock:
            self._sock.close()
            self._sock = None
