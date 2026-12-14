"""Paths for the portable app, source checkout, and the current SteamVR runtime."""

from pathlib import Path
import json
import os
import subprocess
import sys
from tempfile import NamedTemporaryFile


def project_root() -> Path:
    if getattr(sys, "frozen", False):
        return Path(sys.executable).resolve().parent
    return Path(__file__).resolve().parents[2]


ROOT = project_root()
DRIVER = ROOT / "driver" / "cf20vive"
APP_DATA = Path(os.environ.get("LOCALAPPDATA", Path.home() / "AppData/Local"))
OPENVR_PATHS = Path(os.environ.get("VR_PATHREG_OVERRIDE") or APP_DATA / "openvr" / "openvrpaths.vrpath")
VIGEM_RELEASE = "https://github.com/nefarius/ViGEmBus/releases/latest"


def vr_paths() -> dict:
    try:
        data = json.loads(OPENVR_PATHS.read_text(encoding="utf-8-sig"))
        return data if isinstance(data, dict) else {}
    except (OSError, ValueError):
        return {}


def normalized(path: str | Path) -> str:
    return os.path.normcase(os.path.abspath(path))


def driver_entries(data: dict) -> list[str]:
    """An unreadable registry is not evidence the driver was removed."""
    values = data.get("external_drivers")
    if values is None:
        values = []
    runtime = data.get("runtime")
    if (data.get("jsonid") != "vrpathreg" or not isinstance(runtime, list)
            or not runtime or not all(isinstance(p, str) and Path(p).is_absolute() for p in runtime)
            or not isinstance(values, list) or not all(isinstance(p, str) and p for p in values)):
        raise ValueError("正在等待有效的 SteamVR 驱动列表。")
    return values


def driver_registered(data=None) -> bool:
    return any(normalized(p) == normalized(DRIVER)
               for p in driver_entries(vr_paths() if data is None else data))


def driver_ready() -> bool:
    try:
        meta = json.loads((DRIVER / "driver.vrdrivermanifest").read_text(encoding="utf-8-sig"))
        return (isinstance(meta, dict) and meta.get("name") == "cf20vive"
                and (DRIVER / "bin" / "win64" / "driver_cf20vive.dll").is_file())
    except (ValueError, OSError):
        return False


def steamvr_bin(data: dict) -> Path:
    driver_entries(data)
    for item in data["runtime"]:
        root = Path(item)
        if root.drive.startswith("\\\\"):
            continue
        directory = root / "bin" / "win64"
        if all((directory / name).is_file() for name in ("vrpathreg.exe", "vrserver.exe")):
            return directory
    raise RuntimeError("找不到 SteamVR，请检查安装目录。")


def _vrpathreg(binary: Path, *args: str) -> int:
    return subprocess.run(
        [str(binary), *args], cwd=binary.parent, capture_output=True,
        timeout=10, creationflags=subprocess.CREATE_NO_WINDOW,
    ).returncode


def register_driver(remove: bool = False) -> bool:
    """Return True only after a verified change. Never edit another driver's entry."""
    data = vr_paths()
    before = driver_entries(data)
    target = normalized(DRIVER)
    if not remove and not driver_ready():
        raise RuntimeError("Vive 驱动文件不完整，请检查 driver/cf20vive。")
    if driver_registered(data) != remove:
        return False
    cli = steamvr_bin(data) / "vrpathreg.exe"
    if not remove:
        # Valve reports 1 if no driver has this name. Do not register competing copies.
        if any(Path(item).name.casefold() == "cf20vive" for item in before):
            raise RuntimeError("另一目录已登记 CF20，请在原目录移除登记。")
        found = _vrpathreg(cli, "finddriver", "cf20vive")
        if found != 1:
            if driver_registered():
                return False
            raise RuntimeError("存在同名驱动或查询失败，未重复登记。")
    if data != vr_paths():
        raise RuntimeError("SteamVR 正在更新驱动列表，请稍后重试。")
    # In SteamVR 2.19.7, 'adddriver' can notify a live vrmonitor even for a
    # VR_PATHREG_OVERRIDE file. Keep automatic repairs silent and narrow:
    # change just our own entry in a full verified snapshot and publish atomically.
    entries = [p for p in before if normalized(p) != target]
    if not remove:
        entries.append(str(DRIVER))
    updated = dict(data, external_drivers=entries)
    _publish(data, updated)
    if vr_paths() != updated:
        raise RuntimeError("登记内容已再次变化，稍后复查。")
    return True


def _publish(before: dict, after: dict) -> None:
    temp = None
    try:
        with NamedTemporaryFile(mode="w", dir=OPENVR_PATHS.parent, prefix=".cf20-",
                                suffix=".tmp", encoding="utf-8", delete=False) as stage:
            temp = Path(stage.name)
            json.dump(after, stage, ensure_ascii=False, indent="\t", separators=(",", " : "))
            stage.write("\n")
            stage.flush()
            os.fsync(stage.fileno())
        # An incomplete or concurrently modified registry must never be overwritten.
        if before != vr_paths():
            raise RuntimeError("驱动列表发生变化，已取消本次写入。")
        temp.replace(OPENVR_PATHS)
    finally:
        if temp is not None:
            temp.unlink(missing_ok=True)


def launch_steamvr(restart: bool) -> None:
    """Only called by an explicit user action, never by the automatic repair loop."""
    data = vr_paths()
    if not driver_registered(data) or not driver_ready():
        raise RuntimeError("CF20 登记尚未完成，未启动 SteamVR。")
    directory = steamvr_bin(data)
    args = ([str(directory / "vrmonitor.exe"), "vrmonitor://restartsystem/"] if restart
            else [str(directory / "vrstartup.exe")])
    subprocess.Popen(args, cwd=directory, creationflags=subprocess.CREATE_NO_WINDOW)
