"""Profile / mapping model, JSON I/O and validation (spec 5.4, 5.6, 8.2, 8.3)."""
from __future__ import annotations

import json
from dataclasses import asdict, dataclass, field
from typing import Dict, List, Optional

from .dcsbios.catalog import Catalog, Control

SCHEMA_VERSION = "1.0"
ACTIONS = {"INC", "DEC", "TOGGLE", "SET", "PRESS", "RELEASE", "CYCLE"}
INPUT_TYPES = {"button", "encoder", "pot"}
DISPLAY_MODES = {"always", "on_input", "on_change"}


@dataclass
class Action:
    action: str
    step: int = 1                 # INC/DEC: multiples of the control's step
    value: Optional[int] = None   # SET
    values: List[int] = field(default_factory=list)  # CYCLE


@dataclass
class DisplayCfg:
    enabled: bool = True
    show_label: bool = True
    show_value: bool = True
    show_unit: bool = True
    stale_timeout_ms: int = 1000
    label: str = ""   # short label; defaults to control id
    unit: str = ""
    page: int = 0
    mode: str = "always"   # always | on_input | on_change (spec 9.3)
    hold_s: float = 2.0    # on_input: how long the value stays visible
    widget: str = "auto"   # auto (knob for encoder/pot, button for button) | text


@dataclass
class Mapping:
    mapping_id: str
    input_type: str
    input_id: int
    control_id: str
    clockwise: Optional[Action] = None
    counterclockwise: Optional[Action] = None
    press: Optional[Action] = None
    release: Optional[Action] = None
    long_press: Optional[Action] = None
    invert: bool = False
    display: DisplayCfg = field(default_factory=DisplayCfg)


@dataclass
class DeviceProfile:
    device_id: str  # flash_uid hex
    alias: str = ""
    mappings: List[Mapping] = field(default_factory=list)


@dataclass
class Profile:
    profile_name: str
    aircraft: str = "FA-18C"
    devices: List[DeviceProfile] = field(default_factory=list)
    schema_version: str = SCHEMA_VERSION


# ---- JSON -----------------------------------------------------------------
def _act(d: Optional[dict]) -> Optional[Action]:
    return Action(**d) if d else None


def to_json(profile: Profile) -> str:
    def clean(o):
        if isinstance(o, dict):
            return {k: clean(v) for k, v in o.items() if v is not None}
        if isinstance(o, list):
            return [clean(v) for v in o]
        return o
    return json.dumps(clean(asdict(profile)), indent=2, ensure_ascii=False)


def from_json(text: str) -> Profile:
    raw = json.loads(text)
    if raw.get("schema_version") != SCHEMA_VERSION:
        raise ValueError(f"unsupported schema_version {raw.get('schema_version')!r}")
    devs = []
    for d in raw.get("devices", []):
        ms = []
        for m in d.get("mappings", []):
            ms.append(Mapping(
                mapping_id=m["mapping_id"], input_type=m["input_type"],
                input_id=m["input_id"], control_id=m["control_id"],
                clockwise=_act(m.get("clockwise")),
                counterclockwise=_act(m.get("counterclockwise")),
                press=_act(m.get("press")), release=_act(m.get("release")),
                long_press=_act(m.get("long_press")),
                invert=m.get("invert", False),
                display=DisplayCfg(**m.get("display", {}))))
        devs.append(DeviceProfile(d["device_id"], d.get("alias", ""), ms))
    return Profile(raw["profile_name"], raw.get("aircraft", "FA-18C"), devs)


# ---- action -> DCS-BIOS (interface, argument) --------------------------------
class ResolveError(ValueError):
    pass


def resolve(control: Control, act: Action, count: int = 1):
    """Map a logical action to (interface, argument) using only inputs the
    control really declares. Never invents a command."""
    ifs = {i.interface: i for i in control.inputs}
    a = act.action
    if a in ("INC", "DEC"):
        sign = 1 if a == "INC" else -1
        if "variable_step" in ifs:
            vs = ifs["variable_step"]
            delta = sign * act.step * (vs.suggested_step or 0) * count
            if delta == 0:
                raise ResolveError("variable_step has no suggested_step")
            mx = vs.max_value or 0
            return "variable_step", max(-mx, min(mx, delta))
        if "fixed_step" in ifs:
            return "fixed_step", a
        raise ResolveError(f"{control.identifier}: no step input for {a}")
    if a == "TOGGLE":
        if any(i.interface == "action" and i.argument == "TOGGLE" for i in control.inputs):
            return "action", "TOGGLE"
        raise ResolveError(f"{control.identifier}: no TOGGLE action")
    if a in ("SET", "PRESS", "RELEASE"):
        if "set_state" not in ifs:
            raise ResolveError(f"{control.identifier}: no set_state input")
        v = {"PRESS": 1, "RELEASE": 0}.get(a, act.value)
        if v is None or not 0 <= v <= (ifs["set_state"].max_value or 0):
            raise ResolveError(f"{control.identifier}: {a} value {v!r} out of range")
        return "set_state", v
    if a == "CYCLE":
        raise ResolveError("CYCLE is resolved by the engine")
    raise ResolveError(f"unknown action {a!r}")


# ---- validation (spec 8.3) -----------------------------------------------------
def validate(profile: Profile, catalog: Catalog,
             connected: Optional[set] = None) -> List[str]:
    errs: List[str] = []
    if profile.schema_version != SCHEMA_VERSION:
        errs.append(f"schema_version {profile.schema_version!r} unsupported")
    seen: Dict[tuple, str] = {}
    for dev in profile.devices:
        if connected is not None and dev.device_id not in connected:
            errs.append(f"device {dev.alias or dev.device_id}: not connected")
        for m in dev.mappings:
            w = f"{dev.alias or dev.device_id}/{m.mapping_id}"
            if m.input_type not in INPUT_TYPES:
                errs.append(f"{w}: bad input type {m.input_type!r}")
            key = (dev.device_id, m.input_type, m.input_id)
            if key in seen:
                errs.append(f"{w}: input already mapped by {seen[key]} (duplicate)")
            seen[key] = m.mapping_id
            if m.display.mode not in DISPLAY_MODES:
                errs.append(f"{w}: unknown display mode {m.display.mode!r}")
            if m.display.enabled:
                pk = (dev.device_id, "page", m.display.page)
                if pk in seen:
                    errs.append(f"{w}: display page {m.display.page} already used by {seen[pk]}")
                seen[pk] = m.mapping_id
            ctrl = catalog.controls.get(m.control_id)
            if ctrl is None:
                errs.append(f"{w}: control {m.control_id!r} not in catalog")
                continue
            for name in ("clockwise", "counterclockwise", "press", "release", "long_press"):
                act: Optional[Action] = getattr(m, name)
                if act is None:
                    continue
                if act.action not in ACTIONS:
                    errs.append(f"{w}.{name}: unknown action {act.action!r}")
                    continue
                if act.action in ("INC", "DEC") and act.step < 1:
                    errs.append(f"{w}.{name}: step must be >= 1")
                    continue
                try:
                    if act.action == "CYCLE":
                        sm = next((i for i in ctrl.inputs if i.interface == "set_state"), None)
                        if sm is None or not act.values or any(
                                not 0 <= v <= (sm.max_value or 0) for v in act.values):
                            raise ResolveError("CYCLE needs set_state and in-range values")
                    else:
                        resolve(ctrl, act)
                except ResolveError as e:
                    errs.append(f"{w}.{name}: {e}")
            if m.input_type == "encoder" and not (m.clockwise or m.counterclockwise):
                errs.append(f"{w}: encoder has no action")
            if m.input_type == "button" and not (m.press or m.release or m.long_press):
                errs.append(f"{w}: button has no action")
            if m.input_type == "pot" and "set_state" not in {i.interface for i in ctrl.inputs}:
                errs.append(f"{w}: pot needs a set_state control")
    return errs


def default_actions(input_type: str, control: Control) -> dict:
    """Suggest sensible actions for a freshly assigned control (user can edit).

    Returns Mapping keyword arguments. Only actions the control really supports.
    """
    ifs = {i.interface for i in control.inputs}
    toggle = any(i.interface == "action" and i.argument == "TOGGLE" for i in control.inputs)
    out: dict = {}
    if input_type == "encoder":
        if ifs & {"variable_step", "fixed_step"}:
            out = {"clockwise": Action("INC"), "counterclockwise": Action("DEC")}
    elif input_type == "button":
        if toggle:
            out = {"press": Action("TOGGLE")}
        elif "set_state" in ifs:
            mx = next(i.max_value for i in control.inputs if i.interface == "set_state")
            if mx == 1:
                out = {"press": Action("PRESS"), "release": Action("RELEASE")}
            else:
                out = {"press": Action("SET", value=mx)}
        elif "fixed_step" in ifs:
            out = {"press": Action("INC")}
    return out
