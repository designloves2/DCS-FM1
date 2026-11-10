"""FlashDevice interface, ID policy and a Virtual Flash for logic tests."""
from __future__ import annotations

import abc
from typing import Dict, Optional

SECTOR = 4096
BLOCK = 65536
PAGE = 256
CAPACITY = 1 << 20  # 1 MiB

# Only these JEDEC IDs may be written/erased (spec 3.2, 4.0). Everything else is read-only.
ALLOWED_IDS: Dict[int, str] = {0x856014: "Puya P25Q80H", 0xB36014: "UCUN UC25HQ80"}


class FlashError(Exception):
    pass


class UnknownFlashError(FlashError):
    """Write/erase attempted on a chip that is not on the allow-list."""


class WriteProtectError(FlashError):
    pass


class PowerLossError(FlashError):
    pass


class FlashDevice(abc.ABC):
    uid: bytes
    capacity: int

    @abc.abstractmethod
    def read_jedec_id(self) -> int: ...

    @abc.abstractmethod
    def read_status(self) -> int: ...

    @abc.abstractmethod
    def wait_ready(self) -> None: ...

    @abc.abstractmethod
    def read(self, addr: int, n: int) -> bytes: ...

    @abc.abstractmethod
    def erase_sector(self, addr: int) -> None: ...

    @abc.abstractmethod
    def erase_block(self, addr: int) -> None: ...

    @abc.abstractmethod
    def write(self, addr: int, data: bytes) -> None: ...

    def verify(self, addr: int, data: bytes) -> bool:
        return self.read(addr, len(data)) == data


class GuardedFlash(FlashDevice):
    """Wraps any device: reads always pass; erase/write only for allowed chips of
    the expected capacity (BAK-003). The ID is re-read before every mutation."""

    def __init__(self, inner: FlashDevice) -> None:
        self._d = inner
        self.uid = inner.uid
        self.capacity = inner.capacity

    @property
    def writable(self) -> bool:
        return self._d.read_jedec_id() in ALLOWED_IDS and self._d.capacity == CAPACITY

    def _check(self) -> None:
        jid = self._d.read_jedec_id()
        if jid not in ALLOWED_IDS:
            raise UnknownFlashError(f"JEDEC ID 0x{jid:06X} not allowed: read-only")
        if self._d.capacity != CAPACITY:
            raise UnknownFlashError(f"unexpected capacity {self._d.capacity}")

    def read_jedec_id(self):
        return self._d.read_jedec_id()

    def read_status(self):
        return self._d.read_status()

    def wait_ready(self):
        return self._d.wait_ready()

    def read(self, addr, n):
        return self._d.read(addr, n)

    def erase_sector(self, addr):
        self._check()
        self._d.erase_sector(addr)

    def erase_block(self, addr):
        self._check()
        self._d.erase_block(addr)

    def write(self, addr, data):
        self._check()
        self._d.write(addr, data)


class VirtualFlash(FlashDevice):
    """NOR model: erase -> 0xFF, program can only clear bits (AND), bounds checked.
    Fault injection: write protect, power loss after N programmed bytes."""

    def __init__(self, jedec: int = 0x856014, uid: Optional[bytes] = None,
                 image: Optional[bytes] = None, capacity: int = CAPACITY) -> None:
        self.jedec = jedec
        self.uid = uid or b"\x00" * 8
        self.capacity = capacity
        self.mem = bytearray(image if image is not None else b"\xFF" * capacity)
        if len(self.mem) != capacity:
            raise ValueError("image size != capacity")
        self.write_protected = False
        self.power_loss_after: Optional[int] = None  # programmed-byte budget

    def read_jedec_id(self):
        return self.jedec

    def read_status(self):
        return 0

    def wait_ready(self):
        return None

    def _range(self, addr: int, n: int) -> None:
        if addr < 0 or n < 0 or addr + n > self.capacity:
            raise FlashError(f"range 0x{addr:X}+{n} out of bounds")

    def read(self, addr, n):
        self._range(addr, n)
        return bytes(self.mem[addr:addr + n])

    def _erase(self, addr: int, size: int) -> None:
        if self.write_protected:
            raise WriteProtectError("write protected")
        if addr % size:
            raise FlashError(f"erase address 0x{addr:X} not aligned to {size}")
        self._range(addr, size)
        if self.power_loss_after is not None:
            self.mem[addr:addr + size // 2] = b"\xFF" * (size // 2)  # half erased
            self.power_loss_after = None
            raise PowerLossError("power lost during erase")
        self.mem[addr:addr + size] = b"\xFF" * size

    def erase_sector(self, addr):
        self._erase(addr, SECTOR)

    def erase_block(self, addr):
        self._erase(addr, BLOCK)

    def write(self, addr, data):
        if self.write_protected:
            raise WriteProtectError("write protected")
        self._range(addr, len(data))
        if addr // PAGE != (addr + max(len(data), 1) - 1) // PAGE:
            raise FlashError("program crosses a page boundary")
        for i, b in enumerate(data):
            if self.power_loss_after is not None:
                if self.power_loss_after <= 0:
                    self.power_loss_after = None
                    raise PowerLossError("power lost during program")
                self.power_loss_after -= 1
            self.mem[addr + i] &= b
