"""One BLE session, independent of the selected output mode."""

import asyncio
import json
import re
from pathlib import Path
from tempfile import NamedTemporaryFile
from dataclasses import dataclass, replace
from queue import Empty, SimpleQueue
from threading import Thread
import time

from bleak import BleakClient, BleakScanner

from .paths import APP_DATA
from .outputs import OutputRouter
from .settings import Mode, Profile
from .protocol import (
    HAND_LEFT, HAND_RIGHT, NOTIFY, decode, is_cf20, valid_hand,
)


@dataclass(frozen=True, slots=True)
class Device:
    address: str
    name: str
    rssi: int | None
    recognized: bool


HISTORY = APP_DATA / "CF20Controller" / "controllers.json"
# Each remembered device may be assigned a hand slot. Devices without an
# explicit assignment default to the right hand, keeping single-handler setups
# and older history files working unchanged.
HANDS_PATH = APP_DATA / "CF20Controller" / "hands.json"


def read_hands() -> dict[str, int]:
    """Return {ADDRESS: hand} from the optional hands map (empty if absent)."""
    try:
        data = json.loads(HANDS_PATH.read_text(encoding="utf-8-sig"))
        hands = data.get("hands") if isinstance(data, dict) else None
        if not isinstance(hands, dict):
            return {}
        result = {}
        for address, hand in hands.items():
            if (isinstance(address, str)
                    and re.fullmatch(r"(?:[0-9a-fA-F]{2}:){5}[0-9a-fA-F]{2}", address)
                    and valid_hand(hand)):
                result[address.upper()] = hand
        return result
    except (ValueError, OSError):
        return {}


def save_hands(hands: dict[str, int]) -> None:
    try:
        HANDS_PATH.parent.mkdir(parents=True, exist_ok=True)
        with NamedTemporaryFile("w", dir=HANDS_PATH.parent, encoding="utf8",
                                delete=False) as f:
            json.dump({"hands": hands}, f)
        Path(f.name).replace(HANDS_PATH)
    except OSError:
        pass


def read_history():
    try:
        data = json.loads(HISTORY.read_text(encoding="utf-8-sig"))
        if not isinstance(data, dict) or not isinstance(data.get("addresses"), list):
            return True, []
        addresses = [a.upper() for a in data["addresses"] if isinstance(a, str)
                     and re.fullmatch(r"(?:[0-9a-fA-F]{2}:){5}[0-9a-fA-F]{2}", a)]
        return data.get("enabled", True) is True, list(dict.fromkeys(addresses))
    except (ValueError, OSError):
        return True, []


class BluetoothWorker:
    def __init__(self, events: SimpleQueue, profiles: dict[Mode, Profile] | None = None,
                 hand: int = HAND_RIGHT):
        self.events = events
        self.commands = SimpleQueue()
        self.hand = hand if valid_hand(hand) else HAND_RIGHT
        self.hands = read_hands()
        self.router = OutputRouter(lambda text: self.emit("output", text), profiles)
        self.found = {}
        self.auto, self.known_all = read_history()
        # Only auto-connect devices assigned to this worker's hand. Devices
        # with no assignment belong to the right hand (backward compatible).
        self.known = [a for a in self.known_all
                      if self.hands.get(a, HAND_RIGHT) == self.hand]
        self.search = None
        self.suspended = False
        self.retry_at = 0.0
        self.pending_address = None
        self.running = False
        self.job: asyncio.Task | None = None
        self.token = None
        self.listening = False
        self.sample_time = 0.0
        self.sample_buttons = 0
        self.last_data = 0.0
        self.thread = Thread(target=self.run, name="CF20 BLE", daemon=True)

    def start(self) -> None:
        self.thread.start()

    def send(self, command: str, argument=None) -> None:
        self.commands.put((command, argument))

    def emit(self, kind: str, value) -> None:
        self.events.put((kind, value))

    def link(self, state: str, text: str) -> None:
        self.emit("link", (state, text))

    def run(self) -> None:
        try:
            asyncio.run(self.loop())
        except Exception as error:
            self.router.reset()
            self.link("idle", f"蓝牙工作线程异常。{type(error).__name__} · {error}")

    async def loop(self) -> None:
        self.running = True
        while self.running:
            for _ in range(32):
                try:
                    command, argument = self.commands.get_nowait()
                except Empty:
                    break
                if command in ("scan", "connect", "disconnect", "close", "auto"):
                    await self.stop_search()
                self.dispatch(command, argument)
                if not self.running:
                    break
            if not self.running:
                break

            now = time.monotonic()
            self.check_auto(now)
            if self.listening and self.last_data and now - self.last_data > 2.5:
                self.last_data = 0.0
                self.router.reset()
                self.link("connected", "蓝牙在线，暂时没有手柄数据。按一下手柄唤醒。")
                self.emit("sample", None)
            self.router.tick(now)
            await asyncio.sleep(0.02)

        if self.job is not None and not self.job.done():
            self.job.cancel()
            await asyncio.gather(self.job, return_exceptions=True)
        self.router.reset()
        self.emit("stopped", None)

    def save_history(self):
        try:
            HISTORY.parent.mkdir(parents=True, exist_ok=True)
            with NamedTemporaryFile("w", dir=HISTORY.parent, encoding="utf8",
                                    delete=False) as f:
                json.dump({"enabled": self.auto, "addresses": self.known_all}, f)
            Path(f.name).replace(HISTORY)
        except OSError:
            self.emit("history_error", "设备记录保存失败，本次运行仍可使用。")
        # Persist the address -> hand assignment alongside the device list.
        if self.hand == HAND_RIGHT:
            merged = dict(read_hands())
        else:
            merged = dict(self.hands)
        for address in self.known_all:
            merged.setdefault(address, HAND_RIGHT)
        self.hands = merged
        save_hands(merged)

    async def stop_search(self):
        if self.search is not None:
            self.search.cancel()
            await asyncio.gather(self.search, return_exceptions=True)
            self.search = None

    def check_auto(self, now):
        if not self.auto or not self.known or self.suspended or now < self.retry_at:
            return
        if self.job is not None and not self.job.done():
            return
        if self.search is None:
            self.link("idle", f"等待已记住的手柄开机（{len(self.known)} 台）· 唤醒后自动连接")
            self.search = asyncio.create_task(BleakScanner.find_device_by_filter(
                lambda device, adv: device.address.upper() in self.known, timeout=30.0))
            return
        if not self.search.done():
            return
        task, self.search = self.search, None
        try:
            device = task.result()
        except (Exception, asyncio.CancelledError):
            self.link("idle", "蓝牙扫描暂不可用，5 秒后自动重试。")
            self.retry_at = now + 5
            return
        if device is None or device.address.upper() not in self.known:
            return
        self.found[device.address] = device
        self.emit("devices", [Device(device.address, device.name or "CF20", None, True)])
        self.launch(self.connect(device))

    def dispatch(self, command: str, argument) -> None:
        busy = self.job is not None and not self.job.done()
        if command == "auto":
            self.auto = bool(argument)
            self.suspended = False
            self.retry_at = 0
            self.save_history()
            if not busy:
                self.link("idle", "请首次扫描并连接手柄。" if self.auto else "自动连接已关闭")
        elif command == "scan" and not busy:
            self.launch(self.scan())
        elif command == "connect" and not busy:
            device = self.found.get(argument)
            if device is None:
                self.link("idle", "请先重新扫描并选择手柄。")
            else:
                self.suspended = False
                self.launch(self.connect(device))
        elif command in ("disconnect", "close"):
            self.suspended = True
            self.router.reset()
            self.listening = False
            self.token = None
            if busy:
                self.link("disconnecting", "正在断开")
                self.job.cancel()
            else:
                self.link("idle", "未连接")
            if command == "close":
                self.running = False
        elif command == "mode":
            self.router.switch(Mode(argument))
        elif command == "profiles":
            self.router.configure(argument)
        elif command == "pause":
            self.router.set_paused(bool(argument))
        elif command == "recenter":
            self.router.recenter()

    def launch(self, operation) -> None:
        self.job = asyncio.create_task(operation)
        self.job.add_done_callback(self.finished)

    def finished(self, task) -> None:
        if task is self.job and task.cancelled():
            self.link("idle", "操作已取消")

    async def scan(self) -> None:
        self.link("scanning", "正在扫描蓝牙。请按一下 CF20 的按键唤醒。")
        try:
            found = await BleakScanner.discover(timeout=5.0, return_adv=True)
            devices = []
            self.found.clear()
            for address, (device, advertisement) in found.items():
                name = advertisement.local_name or device.name or "未命名 BLE 设备"
                recognized = is_cf20(name, advertisement.service_uuids or [])
                if not recognized and device.name:
                    recognized = is_cf20(device.name, [])
                self.found[address] = device
                devices.append(Device(address, name, advertisement.rssi, recognized))
            devices.sort(key=lambda item: (not item.recognized, -item.rssi))
            self.emit("devices", devices)
            matches = sum(item.recognized for item in devices)
            self.link("idle", f"找到 {matches} 个疑似 CF20。选中手柄后点连接。" if matches else
                      "没有匹配到 CF20 名称。唤醒后重扫，也可查看其他 BLE 设备。")
            self.retry_at = time.monotonic() + (10 if devices else 1)
        except asyncio.CancelledError:
            self.link("idle", "已取消扫描")
            raise
        except Exception as error:
            self.link("idle", f"扫描失败。{type(error).__name__} · {error}")

    async def connect(self, device) -> None:
        self.link("connecting", "正在连接 CF20 并订阅输入数据")
        disconnected = asyncio.Event()
        loop = asyncio.get_running_loop()
        token, client = object(), None
        self.token = token
        self.pending_address = device.address.upper()
        self.last_data = 0.0
        self.sample_time = 0.0
        self.sample_buttons = 0
        self.router.reset()
        result = "手柄已断开"
        try:
            client = BleakClient(
                device,
                disconnected_callback=lambda _: loop.call_soon_threadsafe(disconnected.set),
                timeout=10.0,
                winrt={"use_cached_services": False},
            )
            await asyncio.wait_for(client.connect(), timeout=14.0)
            characteristic = client.services.get_characteristic(NOTIFY)
            if characteristic is None:
                raise RuntimeError("设备没有 CF20 输入特征，请确认选中的蓝牙设备。")
            self.listening = True
            await asyncio.wait_for(
                client.start_notify(characteristic, lambda _, data: self.packet(token, data)),
                timeout=6.0,
            )
            if not self.last_data:
                self.link("connected", "蓝牙已连接，等待 CF20 数据")
            while not disconnected.is_set():
                # A stale WinRT connection may never report a disconnect after sleep.
                try:
                    await asyncio.wait_for(disconnected.wait(), timeout=12)
                except TimeoutError:
                    if self.auto and not self.last_data:
                        result = "手柄暂时无数据，等待重新唤醒。"
                        break
        except asyncio.CancelledError:
            result = "已断开"
            raise
        except Exception as error:
            result = (
                f"连接失败。{type(error).__name__} · {error}。"
                "请退出其他 CF20 工具，断开手机连接，唤醒手柄后重新扫描。"
            )
        finally:
            self.token = None
            self.listening = False
            self.last_data = 0.0
            self.router.reset()
            self.emit("sample", None)
            if client is not None:
                try:
                    await asyncio.wait_for(client.disconnect(), timeout=4.0)
                except (Exception, asyncio.CancelledError):
                    pass
            self.retry_at = time.monotonic() + 1.5
            if self.suspended and self.auto and self.known:
                result = "已手动断开，重新勾选「自动连接」或重开程序可恢复。"
            self.link("idle", result)

    def packet(self, token, raw: bytearray) -> None:
        if not self.listening or self.token is not token:
            return
        report = decode(raw)
        if report is None:
            return
        now = time.monotonic()
        if not self.last_data:
            self.link("connected", "CF20 已连接，收到有效数据")
        if self.pending_address:
            address, self.pending_address = self.pending_address, None
            if address not in self.known_all:
                self.known_all.append(address)
            # Stamp this controller's hand onto its assignment.
            self.hands[address] = self.hand
            if address not in self.known:
                self.known.append(address)
            self.save_history()
        self.last_data = now
        # Tag the report with the hand that produced it so ViveRouter can route
        # it to the correct SteamVR controller.
        tagged = replace(report, hand=self.hand)
        self.router.report(tagged, now)
        if report.buttons != self.sample_buttons or now - self.sample_time >= 0.12:
            self.sample_time = now
            self.sample_buttons = report.buttons
            self.emit("sample", tagged)
