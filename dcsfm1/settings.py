"""Small per-user settings file (paths the Firmware window remembers)."""
from __future__ import annotations

import json
import os
from dataclasses import asdict, dataclass, field


def settings_path() -> str:
    base = os.environ.get("APPDATA") or os.path.expanduser("~")
    return os.path.join(base, "DCS-FM1", "settings.json")


def default_backup_dir() -> str:
    docs = os.path.join(os.path.expanduser("~"), "Documents")
    return os.path.join(docs if os.path.isdir(docs) else os.path.expanduser("~"), "DCS-FM1", "backups")


@dataclass
class Settings:
    mflasher_exe: str = ""
    dcs_package: str = ""
    stock_package: str = ""
    backup_dir: str = field(default_factory=default_backup_dir)

    @classmethod
    def load(cls, path: str | None = None) -> "Settings":
        p = path or settings_path()
        s = cls()
        try:
            with open(p, encoding="utf-8") as f:
                raw = json.load(f)
            for k in asdict(s):
                if isinstance(raw.get(k), str):
                    setattr(s, k, raw[k])
        except (OSError, ValueError):
            pass
        if not s.dcs_package:
            guess = r"C:\AI\fm1-firmware\fm1-base\dcs_fm1\build\dcsfm1.fwsc"
            s.dcs_package = guess if os.path.isfile(guess) else ""
        return s

    def save(self, path: str | None = None) -> None:
        p = path or settings_path()
        os.makedirs(os.path.dirname(p), exist_ok=True)
        with open(p, "w", encoding="utf-8") as f:
            json.dump(asdict(self), f, indent=2)
