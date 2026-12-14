"""Track the user's own CF20 registration without replacing SteamVR configuration."""

from dataclasses import dataclass
import json
from pathlib import Path
from queue import Queue, Empty
from threading import Thread
import time

from . import paths
from .steamvr import RuntimeStatus, runtime_status


PREFERENCE = paths.APP_DATA / "CF20Controller" / "vive-repair.json"


def save_preference(enabled: bool):
    PREFERENCE.parent.mkdir(parents=True, exist_ok=True)
    temp = PREFERENCE.with_suffix(".tmp")
    temp.write_text(json.dumps({"path": str(paths.DRIVER), "enabled": enabled},
                               ensure_ascii=False), encoding="utf-8")
    temp.replace(PREFERENCE)


def read_preference(registered: bool) -> bool:
    try:
        data = json.loads(PREFERENCE.read_text(encoding="utf-8-sig"))
    except FileNotFoundError:
        # Adopt only an existing registration. Never install a fresh copy on first run.
        if registered:
            save_preference(True)
        return registered
    except (ValueError, OSError):
        return False
    return (isinstance(data, dict) and isinstance(data.get("path"), str)
            and paths.normalized(data["path"]) == paths.normalized(paths.DRIVER)
            and data.get("enabled") is True)


def disabled_by_steamvr(data):
    config = data.get("config")
    if not isinstance(config, list) or not config or not isinstance(config[0], str):
        return False
    try:
        settings = json.loads((Path(config[0]) / "steamvr.vrsettings").read_text(encoding="utf-8-sig"))
        local = settings.get("driver_cf20vive", {})
        return bool(local.get("blocked_by_safe_mode") or local.get("enable") is False
                    or settings.get("steamvr", {}).get("enableSafeMode"))
    except (OSError, ValueError, AttributeError):
        return False


@dataclass(frozen=True)
class View:
    registered: bool | None
    automatic: bool
    live: RuntimeStatus
    text: str
    busy: bool = False
    blocked: bool = False


class DriverWatch:
    """One serial worker owns both manual operations and repairs; Tk never waits for the CLI."""
    def __init__(self, events):
        self.events = events
        self.requests = Queue()
        self.thread = Thread(target=self.run, daemon=True, name="CF20 SteamVR")
        self.automatic = None
        self.previous = None
        self.live = RuntimeStatus()
        self.live_at = 0.0
        self.server_since = 0.0
        self.was_missing = None
        self.retry_at = 0.0
        self.failures = 0
        self.error = ""
        self.remember = ""
        self.last_action = 0.0
        self.waiting = None
        self.deadline = 0.0
        self.stamp = None
        self.data = {}
        self.ready = False
        self.disabled = False
        self.repair_times = []

    def start(self):
        self.thread.start()

    def send(self, action):
        self.requests.put(action)

    def emit(self, registered, text, busy=False, blocked=False):
        view = View(registered, bool(self.automatic), self.live, text, busy, blocked)
        if view != self.previous:
            self.events.put(("driver", view))
            self.previous = view

    def run(self):
        while True:
            try:
                action = self.requests.get(timeout=0.09)
            except Empty:
                action = None
            if action == "stop":
                return
            try:
                self.step(time.monotonic(), action)
            except Exception as exc:
                self.failures += 1
                self.retry_at = time.monotonic() + min(60, 2 ** min(self.failures, 6))
                self.error = f"Vive 驱动检查失败。{str(exc)[:95]}"
                self.stamp = None
                self.emit(None, self.error)

    def registry(self, refresh=False):
        try:
            stat = paths.OPENVR_PATHS.stat()
            stamp = stat.st_mtime_ns, stat.st_size
        except OSError:
            self.stamp = None
            return {}
        if refresh or self.stamp != stamp:
            self.data = paths.vr_paths()
            self.stamp = stamp
        return self.data

    def step(self, now, action=None):
        if action:
            self.previous = None
        probe = bool(action) or now >= self.live_at
        if probe:
            live = runtime_status()
            if self.live.server != live.server:
                self.server_since = now
            self.live = live
            self.live_at = now + 1.6
        data = self.registry(probe)
        try:
            present = paths.driver_registered(data)
        except ValueError:
            self.was_missing = None
            self.emit(None, "暂时读不到 SteamVR 驱动列表。请确保 SteamVR 已安装，程序会自动重查。")
            return
        if self.automatic is None:
            self.automatic = read_preference(present)

        if action:
            self.error = ""
            self.retry_at = 0
            self.failures = 0
            self.remember = ""
        if action in ("off", "remove", "on", "add"):
            enabled = action in ("on", "add")
            save_preference(enabled)
            self.automatic = enabled
        if action == "remove":
            # Persist opt-out first; a concurrent removal must never become an add.
            paths.register_driver(remove=True)
            self.waiting = None
            self.stamp = None
            self.remember = "已关闭自动修复，退出 SteamVR 后释放驱动。"
            self.last_action = now
            self.emit(False, self.remember)
            return
        if probe or (not present and self.was_missing is None):
            self.ready = paths.driver_ready()
            self.disabled = disabled_by_steamvr(data)
        if not self.ready:
            self.emit(present, "驱动文件不完整。请检查 driver/cf20vive 目录。", blocked=True)
            return
        if self.disabled:
            self.waiting = None
            self.emit(present, "SteamVR 已停用驱动。请在「管理加载项」中检查 cf20vive。", blocked=True)
            return

        if present:
            self.was_missing = None
        elif self.was_missing is None:
            self.was_missing = now

        if self.error and now < self.retry_at and not action:
            self.emit(present, self.error)
            return
        self.error = ""
        # Two observations allow a writer to finish. The CLI re-reads immediately before writing.
        due = not present and self.automatic and now - self.was_missing >= 0.075
        if not present and (action in ("add", "repair") or due):
            self.repair_times = [t for t in self.repair_times if now - t < 15]
            if not action and len(self.repair_times) >= 3:
                self.emit(False, "其他程序正在反复改写登记，等待列表稳定后重试。")
                return
            self.repair_times.append(now)
            self.emit(False, "正在补回 CF20 驱动登记…", busy=True)
            changed = paths.register_driver()
            present = paths.driver_registered(self.registry(True))
            if not present:
                raise RuntimeError("登记未保留，稍后重试。")
            self.was_missing = None
            self.failures = 0
            if changed:
                self.remember = "已补回登记。"
                self.last_action = now
        if action == "repair" and self.waiting is None:
            self.live = runtime_status()
            if self.live.listener and not self.live.online:
                self.emit(present, "端口 47620 被其他程序占用，未重启 SteamVR。", blocked=True)
                return
            if self.live.starting and not self.live.server:
                self.emit(present, "SteamVR 正在切换状态，请稍候。", busy=True)
                return
            paths.launch_steamvr(restart=bool(self.live.server))
            self.waiting = self.live.server
            self.deadline = now + 42
            self.live_at = 0
        if self.waiting is not None:
            if self.live.online and self.waiting != self.live.server:
                self.waiting = None
                self.remember = "修复成功。"
                self.last_action = now
            elif now < self.deadline:
                self.emit(present, "正在等待 SteamVR 加载 CF20 驱动…", busy=True)
                return
            else:
                self.waiting = None
                self.remember = "启动超时，未检测到新的驱动实例。"
                self.last_action = now

        prefix = self.remember if now - self.last_action < 15 else ""
        if not present:
            if self.automatic:
                prefix = ""
            message = "登记丢失，正在复查…" if self.automatic else "未登记。使用模拟 Vive 时可登记驱动。"
        elif self.live.online:
            message = "已登记 · SteamVR 已加载 CF20 驱动"
        elif self.live.listener:
            message = "已登记 · 端口 47620 被其他程序占用"
        elif self.live.server and now - self.server_since >= 12:
            message = "已登记 · 本次未加载，请点「修复并重启 SteamVR」。"
        elif self.live.server or self.live.starting:
            message = "已登记 · 等待 SteamVR 加载驱动"
        else:
            message = "已登记 · SteamVR 未运行"
        self.emit(present, prefix + message)
