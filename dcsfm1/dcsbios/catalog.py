"""DCS-BIOS control catalog loader (spec 5.3).

Reads the generated ``doc/json/<module>.json`` files. A missing directory or
file is a normal state (the JSON is a build artefact of the DCS-BIOS install),
so loaders return empty results and record errors instead of raising.
"""
from __future__ import annotations

import json
import os
import re
from difflib import SequenceMatcher
from dataclasses import dataclass, field
from typing import Dict, List, Optional

DEFAULT_DCSBIOS_DIR = os.path.join(
    os.environ.get("USERPROFILE", ""), "Saved Games", "DCS", "Scripts", "DCS-BIOS"
)


@dataclass(frozen=True)
class InputSpec:
    interface: str  # set_state, variable_step, fixed_step, action, set_string
    description: str = ""
    max_value: Optional[int] = None
    suggested_step: Optional[int] = None
    argument: Optional[str] = None  # fixed_step/action: literal argument


@dataclass(frozen=True)
class OutputSpec:
    address: int
    mask: int
    shift_by: int
    max_value: int
    type: str  # "integer" | "string"
    max_length: Optional[int] = None
    description: str = ""


@dataclass
class Control:
    identifier: str
    category: str
    control_type: str
    description: str
    inputs: List[InputSpec] = field(default_factory=list)
    outputs: List[OutputSpec] = field(default_factory=list)

    @property
    def has_input(self) -> bool:
        return bool(self.inputs)

    @property
    def has_output(self) -> bool:
        return bool(self.outputs)


@dataclass
class Catalog:
    module: str
    controls: Dict[str, Control] = field(default_factory=dict)
    errors: List[str] = field(default_factory=list)
    source_mtime: float = 0.0

    def search(self, text: str) -> List[Control]:
        """Word search: '_' and spaces both separate words, case and word order are ignored
        ('cont ctl ddi' finds the *_DDI_CONT_CTL controls). Tiers, first non-empty wins:
        1 every word is in the identifier; 2 same, tolerating small typos ('clt');
        3 every word is in identifier/description/category; 4 same with typos."""
        words = [w for w in re.split(r"[\s_]+", text.lower()) if w]
        if not words:
            return list(self.controls.values())

        def like(w: str, tok: str) -> bool:
            # a typo, not a fragment: similar length only ('clt' ~ 'ctl', but 'brightness' !~ 'right')
            return w in tok or (len(w) >= 3 and abs(len(w) - len(tok)) <= 1
                                and SequenceMatcher(None, w, tok).ratio() >= 0.66)

        def ident_toks(c: Control) -> List[str]:
            return c.identifier.lower().split("_")

        def all_tok(c: Control) -> List[str]:
            return ident_toks(c) + [t for t in re.split(r"\W+", f"{c.description} {c.category}".lower()) if t]

        tiers = [
            lambda c: all(w in c.identifier.lower().replace("_", " ") for w in words),
            lambda c: all(any(like(w, t) for t in ident_toks(c)) for w in words),
            lambda c: all(w in f"{c.identifier} {c.description} {c.category}".lower().replace("_", " ")
                          for w in words),
            lambda c: all(any(like(w, t) for t in all_tok(c)) for w in words),
        ]
        for ok in tiers:
            hits = [c for c in self.controls.values() if ok(c)]
            if hits:
                return sorted(hits, key=lambda c: c.identifier)
        return []


def _parse_control(category: str, ident: str, raw: dict) -> Control:
    inputs = [
        InputSpec(
            interface=i.get("interface", ""),
            description=i.get("description", ""),
            max_value=i.get("max_value"),
            suggested_step=i.get("suggested_step"),
            argument=i.get("argument"),
        )
        for i in raw.get("inputs", [])
    ]
    outputs = []
    for o in raw.get("outputs", []):
        if "address" not in o:
            continue
        outputs.append(OutputSpec(
            address=o["address"],
            mask=o.get("mask", 0),
            shift_by=o.get("shift_by", 0),
            max_value=o.get("max_value", 0),
            type=o.get("type", "integer"),
            max_length=o.get("max_length"),
            description=o.get("description", ""),
        ))
    return Control(
        identifier=raw.get("identifier", ident),
        category=raw.get("category", category),
        control_type=raw.get("control_type", ""),
        description=raw.get("description", ""),
        inputs=inputs,
        outputs=outputs,
    )


def load_catalog(json_path: str, module: Optional[str] = None) -> Catalog:
    cat = Catalog(module=module or os.path.splitext(os.path.basename(json_path))[0])
    try:
        cat.source_mtime = os.path.getmtime(json_path)
        with open(json_path, encoding="utf-8") as f:
            data = json.load(f)
    except (OSError, json.JSONDecodeError) as e:
        cat.errors.append(f"{json_path}: {e}")
        return cat
    for category, items in data.items():
        if not isinstance(items, dict):
            cat.errors.append(f"{json_path}: category {category!r} is not an object")
            continue
        for ident, raw in items.items():
            try:
                cat.controls[ident] = _parse_control(category, ident, raw)
            except (KeyError, TypeError, AttributeError) as e:
                cat.errors.append(f"{category}/{ident}: {e}")
    return cat


def json_dir(dcsbios_dir: str = DEFAULT_DCSBIOS_DIR) -> str:
    return os.path.join(dcsbios_dir, "doc", "json")


def list_modules(dcsbios_dir: str = DEFAULT_DCSBIOS_DIR) -> List[str]:
    d = json_dir(dcsbios_dir)
    if not os.path.isdir(d):
        return []
    skip = {"AircraftAliases", "CommonData"}
    return sorted(
        f[:-5] for f in os.listdir(d) if f.endswith(".json") and f[:-5] not in skip
    )


def load_module(module: str, dcsbios_dir: str = DEFAULT_DCSBIOS_DIR) -> Catalog:
    return load_catalog(os.path.join(json_dir(dcsbios_dir), f"{module}.json"), module)
