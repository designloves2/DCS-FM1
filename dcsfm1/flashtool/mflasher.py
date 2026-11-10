"""Thin wrapper around the M-Flasher command line (MIT, github.com/jvitkauskas/m-flasher).

M-Flasher does the USB work (chip download mode, flash read / write / verify, its own safety
checks and an automatic backup before the first write). This module only builds its command
lines, streams its output and parses the few things we need. It never writes flash itself.

Command line (from m-flasher src/cli.rs):
  find | download-mode | restart | info | backup [DIR] | restore BACKUP.bin [--keep-bootloader]
  firmware PACKAGE.fwsc [--with-bootloader] [--wipe-settings] | bootloader [--stock PACKAGE.fwsc]
  options: --device PATH --board fm1|smk37 --backup-dir DIR --yes --restart
"""
from __future__ import annotations

import os
import re
import subprocess
import sys
from dataclasses import dataclass
from typing import Callable, Dict, List, Optional, Sequence

LineFn = Callable[[str], None]


class MFlasherError(Exception):
    """M-Flasher refused, failed, or could not be started."""


@dataclass
class Unit:
    kind: str       # "download" (chip download mode, SCSI disk) or "midi" (running, on USB MIDI)
    path: str
    text: str


@dataclass
class Info:
    fields: Dict[str, str]

    @property
    def unit_id(self) -> Optional[str]:
        v = self.fields.get("unit id", "")
        return v if re.fullmatch(r"[0-9a-fA-F]{16}", v) else None

    @property
    def firmware(self) -> str:
        return self.fields.get("firmware", "")

    @property
    def flash_id(self) -> str:
        return self.fields.get("flash", "")

    @property
    def model(self) -> str:
        return self.fields.get("model", "")


def default_exe_candidates() -> List[str]:
    out = []
    env = os.environ.get("MFLASHER_EXE")
    if env:
        out.append(env)
    for base in (r"C:\AI\fm1-firmware\m-flasher\target\release",
                 os.path.join(os.environ.get("LOCALAPPDATA", ""), "M-Flasher"),
                 os.path.join(os.environ.get("ProgramFiles", ""), "M-Flasher")):
        for n in ("m-flasher.exe", "M-Flasher.exe"):
            out.append(os.path.join(base, n))
    return out


def find_exe() -> Optional[str]:
    return next((p for p in default_exe_candidates() if p and os.path.isfile(p)), None)


class SubprocessRunner:
    """Runs the tool, streaming each output line (progress lines use \\r) to on_line."""

    def __init__(self, exe: Sequence[str]) -> None:
        self.exe = list(exe)

    def run(self, args: Sequence[str], on_line: LineFn, timeout: float) -> int:
        try:
            p = subprocess.Popen([*self.exe, *args], stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                                 stdin=subprocess.DEVNULL, text=True, encoding="utf-8", errors="replace",
                                 creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        except OSError as e:
            raise MFlasherError(f"cannot start {self.exe[0]}: {e}") from e
        buf = ""
        import threading
        timer = threading.Timer(timeout, p.kill)
        timer.start()
        try:
            assert p.stdout is not None
            while True:
                ch = p.stdout.read(1)
                if not ch:
                    break
                if ch in "\r\n":
                    if buf.strip():
                        on_line(buf.rstrip())
                    buf = ""
                else:
                    buf += ch
            if buf.strip():
                on_line(buf.rstrip())
            code = p.wait()
        finally:
            timer.cancel()
        return code


class MFlasher:
    def __init__(self, runner, log: LineFn = lambda s: None, backup_dir: Optional[str] = None) -> None:
        self.runner, self.log, self.backup_dir = runner, log, backup_dir

    # ---- plumbing --------------------------------------------------------------------------
    def _run(self, args: List[str], timeout: float = 120.0) -> List[str]:
        lines: List[str] = []

        def on_line(s: str) -> None:
            lines.append(s)
            self.log(s)

        self.log("> m-flasher " + " ".join(args))
        code = self.runner.run(args, on_line, timeout)
        if code != 0:
            msg = next((l for l in reversed(lines) if l.startswith(("Refused:", "error", "Error"))), None)
            raise MFlasherError(msg or (lines[-1] if lines else f"m-flasher exited with code {code}"))
        return lines

    def _dir_args(self) -> List[str]:
        return ["--backup-dir", self.backup_dir] if self.backup_dir else []

    # ---- commands ----------------------------------------------------------------------------
    def find(self) -> List[Unit]:
        units = []
        for l in self._run(["find"], 30):
            if "\t" not in l:
                continue
            path, text = l.split("\t", 1)
            units.append(Unit("midi" if path == "midi" else "download", path, text))
        return units

    def download_mode(self) -> None:
        self._run(["download-mode"], 60)

    def restart(self) -> None:
        self._run(["restart"], 120)

    def info(self) -> Info:
        fields: Dict[str, str] = {}
        for l in self._run(["info", *self._dir_args()], 60):
            m = re.match(r"^  (\S[^\t]*?)\s{2,}(.*)$", l)
            if m and not l.startswith("    "):
                fields[m.group(1).strip()] = m.group(2).strip()
        if not fields:
            raise MFlasherError("m-flasher info returned nothing: is the unit in download mode?")
        return Info(fields)

    def backup(self, directory: str) -> str:
        for l in self._run(["backup", directory], 300):
            m = re.match(r"^Backup saved: (.+)$", l)
            if m:
                return m.group(1).strip()
        raise MFlasherError("m-flasher did not report where the backup was saved")

    def firmware(self, package: str, with_bootloader: bool = False, wipe_settings: bool = False) -> None:
        args = ["firmware", package, "--yes", "--restart", *self._dir_args()]
        if with_bootloader:
            args.append("--with-bootloader")
        if wipe_settings:
            args.append("--wipe-settings")
        self._run(args, 900)

    def restore(self, backup_bin: str, keep_bootloader: bool = False) -> None:
        args = ["restore", backup_bin, "--yes", "--restart", *self._dir_args()]
        if keep_bootloader:
            args.append("--keep-bootloader")
        self._run(args, 900)


def make(exe: Optional[str] = None, log: LineFn = lambda s: None, backup_dir: Optional[str] = None) -> MFlasher:
    path = exe or find_exe()
    if not path:
        raise MFlasherError("M-Flasher not found. Build or download it (github.com/jvitkauskas/m-flasher) "
                            "and set its path (or the MFLASHER_EXE environment variable).")
    return MFlasher(SubprocessRunner([path]), log, backup_dir)
