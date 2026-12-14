"""Per-mode, typed preferences and physical-to-output button assignments."""

from dataclasses import dataclass
from enum import StrEnum
import json
import math
from pathlib import Path
from tempfile import NamedTemporaryFile

from .paths import APP_DATA
from .protocol import BACK, HOME, PAD, TRIGGER, VOLUME_DOWN, VOLUME_UP

SETTINGS_PATH = APP_DATA / "CF20Controller" / "settings.json"
MIN_SENSITIVITY = 0.25
MAX_SENSITIVITY = 3.0
OFF = "disabled"


class Mode(StrEnum):
    VIVE = "vive"
    XBOX = "xbox"
    AIR = "air"
    TOUCH = "touch"


MODE_NAMES = {
    Mode.VIVE: "模拟 Vive",
    Mode.XBOX: "模拟 Xbox 手柄",
    Mode.AIR: "飞鼠",
    Mode.TOUCH: "触摸板鼠标",
}

PHYSICAL_BUTTONS = (
    (TRIGGER, "trigger", "扳机"),
    (PAD, "pad", "触摸板按压"),
    (BACK, "back", "返回"),
    (HOME, "home", "Home"),
    (VOLUME_UP, "volume_up", "音量＋"),
    (VOLUME_DOWN, "volume_down", "音量－"),
)

VIVE_ACTIONS = {
    "trigger": "扳机（点选）",
    "pad": "原生 Vive 触控板按压",
    "menu": "应用菜单",
    "system": "系统键（SteamVR 主面板）",
    "grip": "握把",
    "recenter": "回正",
    OFF: "停用",
}

XBOX_ACTIONS = {
    "a": "A", "b": "B", "x": "X", "y": "Y", "lt": "LT", "rt": "RT",
    "lb": "LB", "rb": "RB", "view": "View", "menu": "菜单键",
    "l3": "左摇杆按压", "r3": "右摇杆按压",
    "dpad_up": "方向键 ↑", "dpad_down": "方向键 ↓",
    "dpad_left": "方向键 ←", "dpad_right": "方向键 →",
    OFF: "停用",
}

MOUSE_ACTIONS = {
    "left": "鼠标左键", "right": "鼠标右键", "middle": "鼠标中键",
    "back": "鼠标后退", "scroll_up": "向上滚动", "scroll_down": "向下滚动",
    "recenter": "回正", OFF: "停用",
}

ACTIONS = {Mode.VIVE: VIVE_ACTIONS, Mode.XBOX: XBOX_ACTIONS, Mode.AIR: MOUSE_ACTIONS, Mode.TOUCH: MOUSE_ACTIONS}
MOUSE_DEFAULTS = ("left", "right", "back", "recenter", "scroll_up", "scroll_down")
DEFAULT_BUTTONS = {
    Mode.VIVE: ("trigger", "pad", "menu", "system", "recenter", "grip"),
    Mode.XBOX: ("rt", "a", "b", "view", "dpad_up", "dpad_down"),
    Mode.AIR: MOUSE_DEFAULTS,
    Mode.TOUCH: MOUSE_DEFAULTS,
}


@dataclass(frozen=True, slots=True)
class Profile:
    flip_horizontal: bool
    flip_vertical: bool
    sensitivity: float
    bindings: tuple[str, ...]

    def active(self, buttons: int) -> frozenset[str]:
        return frozenset(
            action for (mask, _, _), action in zip(PHYSICAL_BUTTONS, self.bindings)
            if buttons & mask and action != OFF
        )


def default_profile(mode: Mode) -> Profile:
    return Profile(mode == Mode.VIVE, False, 1.0, DEFAULT_BUTTONS[mode])


def decode_profile(mode: Mode, data) -> Profile:
    default = default_profile(mode)
    if not isinstance(data, dict):
        return default
    horizontal = data.get("flip_horizontal")
    vertical = data.get("flip_vertical")
    sensitivity = data.get("sensitivity")
    try:
        sensitivity = float(sensitivity) if type(sensitivity) in (int, float) else default.sensitivity
    except OverflowError:
        sensitivity = default.sensitivity
    if not math.isfinite(sensitivity):
        sensitivity = default.sensitivity
    sensitivity = min(MAX_SENSITIVITY, max(MIN_SENSITIVITY, sensitivity))

    bindings = data.get("bindings")
    if not isinstance(bindings, dict):
        bindings = {}
    actions = ACTIONS[mode]
    validated = []
    for (_, key, _), fallback in zip(PHYSICAL_BUTTONS, default.bindings):
        button = bindings.get(key)
        validated.append(button if isinstance(button, str) and button in actions else fallback)
    return Profile(
        horizontal if isinstance(horizontal, bool) else default.flip_horizontal,
        vertical if isinstance(vertical, bool) else default.flip_vertical,
        sensitivity,
        tuple(validated),
    )


def read_profiles(path: Path = SETTINGS_PATH) -> dict[Mode, Profile]:
    try:
        data = json.loads(path.read_text(encoding="utf-8-sig"))
        profiles = data.get("profiles") if isinstance(data, dict) else None
    except (OSError, ValueError, UnicodeError):
        profiles = None
    return {
        mode: decode_profile(mode, profiles.get(mode)) if isinstance(profiles, dict) else default_profile(mode)
        for mode in Mode
    }


def save_profiles(profiles: dict[Mode, Profile], path: Path = SETTINGS_PATH) -> None:
    settings = {"version": 1, "profiles": {}}
    for mode in Mode:
        profile = profiles[mode]
        settings["profiles"][mode] = {
            "flip_horizontal": profile.flip_horizontal,
            "flip_vertical": profile.flip_vertical,
            "sensitivity": profile.sensitivity,
            "bindings": {key: action for (_, key, _), action in zip(PHYSICAL_BUTTONS, profile.bindings)},
        }
    path.parent.mkdir(parents=True, exist_ok=True)
    stage = None
    try:
        with NamedTemporaryFile(mode="w", encoding="utf-8", prefix=".cf20-",
                                suffix=".tmp", dir=path.parent, delete=False) as target:
            stage = Path(target.name)
            json.dump(settings, target, ensure_ascii=False, indent=2)
            target.write("\n")
        stage.replace(path)
    finally:
        if stage is not None and stage.exists():
            stage.unlink()
