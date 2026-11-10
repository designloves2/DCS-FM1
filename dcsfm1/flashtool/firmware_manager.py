"""Firmware switching with safety rules: backup, install DCS, restore backup, restore stock.

The USB work is M-Flasher's (see mflasher.py). The rules here come from the spec (3.2): never
change a unit that has no verified backup of what it runs *now* (which may be M-VAVE's stock
firmware, SLOOP, or any other custom firmware), keep backups per unit, and verify them.
"""
from __future__ import annotations

import glob
import hashlib
import json
import os
import re
import sys
from dataclasses import dataclass
from typing import Callable, List, Optional

from .mflasher import Info, MFlasher, MFlasherError

FLASH_SIZE = 1 << 20
HINT_NO_UNIT = ("No FM-1 found. Connect it with a USB data cable. If it runs custom firmware (Felucca, SLOOP, "
                "Snoop37) hold OCT- and OCT+ for 5 s to enter download mode; with m-bootloader hold REC while "
                "switching it on.")


class FirmwareError(Exception):
    pass


@dataclass
class BackupRecord:
    bin_path: str
    sha256: str
    unit_id: str
    firmware: str
    flash: str
    saved: str


def _sha(path: str) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 16), b""):
            h.update(chunk)
    return h.hexdigest()


def load_record(bin_path: str) -> BackupRecord:
    """A backup M-Flasher wrote (.bin + .json), re-verified: size and SHA-256 must match."""
    jp = os.path.splitext(bin_path)[0] + ".json"
    if not (os.path.isfile(bin_path) and os.path.isfile(jp)):
        raise FirmwareError(f"backup incomplete (need {os.path.basename(bin_path)} and its .json)")
    try:
        with open(jp, encoding="utf-8") as f:
            meta = json.load(f)
    except (OSError, ValueError) as e:
        raise FirmwareError(f"backup description unreadable: {e}")
    if os.path.getsize(bin_path) != FLASH_SIZE:
        raise FirmwareError(f"backup is {os.path.getsize(bin_path)} bytes, expected {FLASH_SIZE}")
    sha = _sha(bin_path)
    if meta.get("sha256") and meta["sha256"] != sha:
        raise FirmwareError("backup image is damaged (SHA-256 does not match its description)")
    return BackupRecord(bin_path, sha, meta.get("unit id", ""), meta.get("firmware", ""),
                        meta.get("flash", ""), meta.get("saved", ""))


class FirmwareManager:
    def __init__(self, mf: MFlasher, backup_dir: str, log: Callable[[str], None] = print,
                 confirm: Callable[[str], bool] = lambda msg: False) -> None:
        self.mf, self.backup_dir, self.log, self.confirm = mf, backup_dir, log, confirm
        mf.backup_dir = backup_dir

    # ---- unit ---------------------------------------------------------------------------------
    def ensure_download_mode(self) -> None:
        units = self.mf.find()
        if any(u.kind == "download" for u in units):
            return
        if any(u.kind == "midi" for u in units):
            self.log("Switching the unit to download mode over USB MIDI...")
            self.mf.download_mode()
            return
        raise FirmwareError(HINT_NO_UNIT)

    def inspect(self) -> Info:
        self.ensure_download_mode()
        return self.mf.info()

    # ---- backups ------------------------------------------------------------------------------
    def backups(self, unit_id: Optional[str] = None) -> List[BackupRecord]:
        out = []
        for jp in sorted(glob.glob(os.path.join(self.backup_dir, "*.json"))):
            bp = os.path.splitext(jp)[0] + ".bin"
            try:
                r = load_record(bp)
            except FirmwareError:
                continue                              # damaged ones are never offered
            if unit_id is None or r.unit_id == unit_id:
                out.append(r)
        return out

    def backup_current(self) -> BackupRecord:
        """Back up whatever is installed. Read twice: the two images must be identical."""
        info = self.inspect()
        if not info.unit_id:
            raise FirmwareError("The unit's ID could not be read, so a backup could not be tied to it. "
                                "Nothing was changed.")
        self.log(f"Backing up {info.firmware or 'the installed firmware'} (unit {info.unit_id})...")
        os.makedirs(self.backup_dir, exist_ok=True)
        first = load_record(self.mf.backup(self.backup_dir))
        second = load_record(self.mf.backup(self.backup_dir))
        if first.sha256 != second.sha256:
            raise FirmwareError("Two reads of the flash differ: check the USB cable and port. Nothing was changed.")
        for p in (second.bin_path, os.path.splitext(second.bin_path)[0] + ".json"):
            try:
                os.remove(p)                          # keep one copy of identical images
            except OSError:
                pass
        self.log(f"Backup verified (two identical reads): {first.bin_path}")
        return first

    def _require_backup(self, info: Info) -> BackupRecord:
        """The write gate: a verified backup of exactly what the unit runs now."""
        if not info.unit_id:
            raise FirmwareError("The unit's ID could not be read: no backup can be tied to it. Nothing was changed.")
        recs = [r for r in self.backups(info.unit_id) if r.firmware == info.firmware]
        if not recs:
            raise FirmwareError(f"No verified backup of this unit's current firmware ({info.firmware or 'unknown'}). "
                                "Use 'Back up current firmware' first. Nothing was changed.")
        return recs[-1]

    # ---- changes (every one: backup gate + confirmation) ------------------------------------------
    def install_dcs(self, package: str) -> None:
        self._check_package(package)
        info = self.inspect()
        rec = self._require_backup(info)
        if not self.confirm(f"Install the DCS firmware on unit {info.unit_id}?\n\nNow running: {info.firmware}\n"
                            f"Backup: {rec.bin_path}\n\nDo not unplug the FM-1 while it writes."):
            self.log("Cancelled; nothing was changed.")
            return
        self.mf.firmware(package)
        self.log("DCS firmware installed. The unit restarts.")

    def restore_backup(self, bin_path: str, keep_bootloader: bool = False) -> None:
        rec = load_record(bin_path)                   # size + SHA-256 re-checked right now
        info = self.inspect()
        if rec.unit_id and info.unit_id and rec.unit_id != info.unit_id:
            raise FirmwareError(f"This backup is of unit {rec.unit_id}, the connected unit is {info.unit_id}. "
                                "Nothing was changed.")
        if not rec.unit_id:
            raise FirmwareError("This backup has no unit ID, so it cannot be matched to this unit. Nothing was changed.")
        # A restore replaces the current contents with a verified backup, so it is always allowed (also when the
        # current firmware is broken). M-Flasher saves what is on the unit now before it writes (we pass --backup-dir).
        if not self.confirm(f"Restore the backup of {rec.firmware or 'the unit'} ({rec.saved})?\n\n"
                            f"Now running: {info.firmware or 'unknown'}\n"
                            "What is on the unit now is saved to the backup folder first.\n\n"
                            "Do not unplug the FM-1 while it writes."):
            self.log("Cancelled; nothing was changed.")
            return
        self.mf.restore(bin_path, keep_bootloader)
        self.log("Backup restored. The unit restarts.")

    def restore_stock(self, stock_package: str, with_bootloader: bool = False) -> None:
        product = self._check_package(stock_package, stock=True)
        info = self.inspect()
        rec = self._require_backup(info)
        if not self.confirm(f"Put M-VAVE's stock firmware ({product}) back on unit {info.unit_id}?\n\n"
                            f"Now running: {info.firmware}\nBackup: {rec.bin_path}\n\n"
                            "Do not unplug the FM-1 while it writes."):
            self.log("Cancelled; nothing was changed.")
            return
        self.mf.firmware(stock_package, with_bootloader=with_bootloader)
        self.log("Stock firmware installed. The unit restarts.")

    # ---- packages -------------------------------------------------------------------------------------
    def _check_package(self, path: str, stock: bool = False) -> str:
        """A readable .fwsc whose identity matches what is asked (stock: M-VAVE's FM-1_0xx)."""
        sys.path.insert(0, os.path.join(os.path.dirname(__file__), "vendor"))
        try:
            import fm1_install as I
            with open(path, "rb") as f:
                raw = f.read()
            product = I.product_of(raw)
        except OSError as e:
            raise FirmwareError(f"cannot read {path}: {e.strerror}")
        except Exception as e:                        # product_of raises InstallError for non-packages
            raise FirmwareError(f"{os.path.basename(path)} is not an FM-1 package ({e})")
        if not re.fullmatch(r"[^_]+_\d+", product):
            raise FirmwareError(f"{os.path.basename(path)} is not an FM-1 package (identity {product!r})")
        if stock and not I.is_stock(product):
            raise FirmwareError(f"{os.path.basename(path)} is {product}, not M-VAVE's stock firmware "
                                "(expected FM-1_0xx, e.g. FM-1_015 / FM-1_016)")
        if not stock and I.is_stock(product):
            raise FirmwareError(f"{os.path.basename(path)} is M-VAVE's stock firmware ({product}), not the DCS one")
        return product
