"""Per-device full-flash backup, verified restore, write gate (spec 3.2)."""
from __future__ import annotations

import hashlib
import json
import os
import time
from dataclasses import dataclass
from typing import Tuple

from .flash import (ALLOWED_IDS, PAGE, SECTOR, FlashDevice, FlashError,
                    GuardedFlash)

CHUNK = 4096


class BackupError(FlashError):
    pass


@dataclass
class Manifest:
    uid: str
    jedec: int
    capacity: int
    sha256: str
    image_file: str
    created: float

    def dumps(self) -> str:
        return json.dumps(self.__dict__, indent=2)


def read_all(dev: FlashDevice) -> bytes:
    out = bytearray()
    for a in range(0, dev.capacity, CHUNK):
        out += dev.read(a, min(CHUNK, dev.capacity - a))
    return bytes(out)


def _stem(dev: FlashDevice) -> str:
    return f"fm1_{dev.uid.hex()}"


def backup(dev: FlashDevice, out_dir: str) -> Manifest:
    """Reads the whole chip twice and requires identical contents (BAK-001).
    Files are named by flash_uid so devices A/B are never mixed."""
    os.makedirs(out_dir, exist_ok=True)
    first = read_all(dev)
    second = read_all(dev)
    if first != second:
        raise BackupError("two consecutive reads differ; refusing to write a backup")
    sha = hashlib.sha256(first).hexdigest()
    stem = _stem(dev)
    with open(os.path.join(out_dir, stem + ".bin"), "wb") as f:
        f.write(first)
    man = Manifest(dev.uid.hex(), dev.read_jedec_id(), dev.capacity, sha,
                   stem + ".bin", time.time())
    with open(os.path.join(out_dir, stem + ".json"), "w") as f:
        f.write(man.dumps())
    return man


def load_backup(dev: FlashDevice, backup_dir: str) -> Tuple[Manifest, bytes]:
    """Loads and re-verifies the stored backup that belongs to THIS device."""
    mp = os.path.join(backup_dir, _stem(dev) + ".json")
    if not os.path.isfile(mp):
        raise BackupError(f"no backup for device {dev.uid.hex()}")
    with open(mp) as f:
        man = Manifest(**json.load(f))
    with open(os.path.join(backup_dir, man.image_file), "rb") as f:
        img = f.read()
    if man.uid != dev.uid.hex():
        raise BackupError("manifest uid mismatch")
    if hashlib.sha256(img).hexdigest() != man.sha256 or len(img) != man.capacity:
        raise BackupError("backup image corrupt (hash mismatch)")
    return man, img


def require_backup(dev: FlashDevice, backup_dir: str) -> Manifest:
    """Write gate: no mutation without a verified backup of this very device."""
    man, _ = load_backup(dev, backup_dir)
    if man.capacity != dev.capacity:
        raise BackupError("backup capacity differs from device")
    return man


@dataclass
class WriteReport:
    sectors_erased: int
    sectors_skipped: int
    verified: bool


def write_image(dev: FlashDevice, image: bytes, backup_dir: str,
                full_verify: bool = True) -> WriteReport:
    """Erase+program only sectors that differ, then read back and verify.
    Enforces: allow-listed chip (GuardedFlash), verified backup present."""
    g = dev if isinstance(dev, GuardedFlash) else GuardedFlash(dev)
    require_backup(g, backup_dir)
    if len(image) != g.capacity:
        raise BackupError(f"image size {len(image)} != capacity {g.capacity}")
    erased = skipped = 0
    for a in range(0, g.capacity, SECTOR):
        want = image[a:a + SECTOR]
        if g.read(a, SECTOR) == want:
            skipped += 1
            continue
        g.erase_sector(a)
        erased += 1
        for p in range(0, SECTOR, PAGE):
            page = want[p:p + PAGE]
            if page != b"\xFF" * PAGE:
                g.write(a + p, page)
    ok = (not full_verify) or g.verify(0, image)
    if not ok:
        raise BackupError("post-write verification failed")
    return WriteReport(erased, skipped, ok)


def restore(dev: FlashDevice, backup_dir: str) -> WriteReport:
    """Recovery: write the device's own stored original image back (BAK-004)."""
    man, img = load_backup(dev, backup_dir)
    if dev.read_jedec_id() != man.jedec:
        raise BackupError("chip ID differs from the one backed up")
    return write_image(dev, img, backup_dir)


def chip_name(dev: FlashDevice) -> str:
    return ALLOWED_IDS.get(dev.read_jedec_id(), "UNKNOWN")
