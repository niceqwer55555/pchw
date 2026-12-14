import ctypes
from pathlib import Path
import json
from queue import Empty, SimpleQueue
import sys
import time
import tkinter as tk
from tkinter import ttk
import webbrowser

from cf20.ble import BluetoothWorker
from cf20.protocol import HAND_LEFT, HAND_NAMES, HAND_RIGHT
from cf20.settings import ACTIONS, MODE_NAMES, PHYSICAL_BUTTONS, Mode, read_profiles, save_profiles
from cf20.settings_ui import SettingsWindow
from cf20.paths import DRIVER, ROOT, VIGEM_RELEASE, driver_ready
from cf20.driver_watch import DriverWatch, View
from cf20.steamvr import RuntimeStatus
from cf20.winmouse import Input


MODE_HINT = {
    Mode.VIVE: "转动手柄控制 Vive 指向，按键可在「设置」中分配。",
    Mode.XBOX: "触摸板控制右摇杆，按键可在「设置」中分配。",
    Mode.AIR: "转动手柄移动光标，方向和灵敏度可调。",
    Mode.TOUCH: "滑动触摸板移动光标，方向和灵敏度可调。",
}


class ControllerWindow:
    def __init__(self, root: tk.Tk, start_worker: bool = True, hand: int = 0):
        self.root = root
        self.events = SimpleQueue()
        self.profiles = read_profiles()
        self.worker = BluetoothWorker(self.events, self.profiles, hand=hand)
        self.hand = self.worker.hand
        self.settings_window = None
        self.last_report = None
        self.previous_buttons = 0
        self.recent_press = ""
        self.start_worker = start_worker
        self.devices = []
        self.selection = []
        self.link_state = "idle"
        self.paused = False
        self.driver_watch = DriverWatch(self.events)
        self.driver_view = None
        self.repair_auto = tk.BooleanVar(value=False)
        self.closing = None
        self.mode = tk.StringVar(value=Mode.VIVE)
        self.show_all = tk.BooleanVar(value=False)
        self.auto_connect = tk.BooleanVar(value=self.worker.auto)
        self.link_text = tk.StringVar(value="首次请扫描并连接手柄，之后可自动连接。" if not self.worker.known else "未连接")
        self.output_text = tk.StringVar(value="等待手柄数据")
        self.mode_hint = tk.StringVar(value=MODE_HINT[Mode.VIVE])
        self.sample_text = tk.StringVar(value="等待输入")
        self.driver_text = tk.StringVar()

        hand_label = HAND_NAMES.get(self.hand, "右手")
        self.title_text = "CF20 控制器 · " + hand_label
        self.root.title(self.title_text)
        self.root.geometry("730x590")
        self.root.minsize(700, 560)
        self.root.configure(background="#edf2f8")
        self.root.protocol("WM_DELETE_WINDOW", self.close)
        self.root.option_add("*Font", ("Microsoft YaHei UI", 10))
        self.build()
        self.update_controls()
        if start_worker:
            self.driver_watch.start()
            self.worker.start()
            self.root.after(50, self.poll)

    def build(self) -> None:
        style = ttk.Style(self.root)
        if "clam" in style.theme_names():
            style.theme_use("clam")
        style.configure("TFrame", background="#edf2f8")
        style.configure("Card.TFrame", background="#ffffff")
        style.configure("TLabel", background="#edf2f8", foreground="#18283c")
        style.configure("Card.TLabel", background="#ffffff", foreground="#18283c")
        style.configure("Muted.TLabel", background="#ffffff", foreground="#526279")
        style.configure("TCheckbutton", background="#ffffff")
        style.configure("Title.TLabel", font=("Microsoft YaHei UI", 22, "bold"), foreground="#142740")
        style.configure("Section.TLabel", background="#ffffff", foreground="#162b42",
                        font=("Microsoft YaHei UI", 10, "bold"))
        style.configure("TButton", padding=(10, 5))
        style.configure("Accent.TButton", background="#2563bc", foreground="white", padding=(12, 5))
        style.map("Accent.TButton", background=[("disabled", "#cfd8e6"), ("active", "#1b529e")],
                  foreground=[("disabled", "#435168")])
        style.configure("Mode.Toolbutton", background="#f2f6fc", foreground="#20364e",
                        padding=(12, 10), anchor="w")
        style.map("Mode.Toolbutton", background=[("selected", "#dceafe"), ("active", "#e5edf8")],
                  foreground=[("selected", "#0f4b95")])

        page = ttk.Frame(self.root, padding=(20, 14))
        page.pack(fill="both", expand=True)
        page.columnconfigure(0, weight=1)

        ttk.Label(page, text="CF20 控制器", style="Title.TLabel").grid(row=0, column=0, sticky="w")

        connection = ttk.Frame(page, padding=(14, 11), style="Card.TFrame")
        connection.grid(row=1, column=0, sticky="ew", pady=(9, 9))
        connection.columnconfigure(0, weight=1)
        heading = ttk.Frame(connection, style="Card.TFrame")
        heading.grid(row=0, column=0, sticky="w")
        ttk.Label(heading, text="蓝牙手柄", style="Section.TLabel").pack(side="left")
        self.auto_connect_box = ttk.Checkbutton(
            heading, text="自动连接", variable=self.auto_connect,
            command=lambda: self.worker.send("auto", self.auto_connect.get()))
        self.auto_connect_box.pack(side="left", padx=(16, 0))
        ttk.Checkbutton(connection, text="显示其他 BLE 设备", variable=self.show_all,
                        command=self.refresh_devices).grid(row=0, column=1, columnspan=3, sticky="e")
        self.device_choice = ttk.Combobox(connection, state="readonly", width=35)
        self.device_choice.grid(row=1, column=0, sticky="ew", padx=(0, 9), pady=(7, 5))
        self.device_choice.bind("<<ComboboxSelected>>", lambda _: self.update_controls())
        self.scan_button = ttk.Button(connection, text="扫描", command=lambda: self.worker.send("scan"))
        self.scan_button.grid(row=1, column=1, padx=(0, 5))
        self.connect_button = ttk.Button(connection, text="连接", style="Accent.TButton", command=self.connect)
        self.connect_button.grid(row=1, column=2, padx=(0, 5))
        self.disconnect_button = ttk.Button(connection, text="断开", command=lambda: self.worker.send("disconnect"))
        self.disconnect_button.grid(row=1, column=3)
        ttk.Label(connection, textvariable=self.link_text, style="Muted.TLabel", wraplength=600).grid(
            row=2, column=0, columnspan=4, sticky="w",
        )

        modes = ttk.Frame(page, padding=(14, 10), style="Card.TFrame")
        modes.grid(row=2, column=0, sticky="ew")
        for column in range(2):
            modes.columnconfigure(column, weight=1, uniform="modes")
        ttk.Label(modes, text="输出模式", style="Section.TLabel").grid(row=0, column=0, sticky="w")
        for index, (mode, name) in enumerate(MODE_NAMES.items()):
            ttk.Radiobutton(
                modes, value=mode, variable=self.mode, text=name,
                command=self.switch, style="Mode.Toolbutton",
            ).grid(row=1 + index // 2, column=index % 2, padx=(0, 5), pady=(5, 0), sticky="ew")

        ttk.Label(modes, textvariable=self.mode_hint, style="Muted.TLabel", wraplength=600).grid(
            row=3, column=0, columnspan=2, sticky="w", pady=(7, 0),
        )
        ttk.Label(modes, textvariable=self.output_text, style="Card.TLabel", wraplength=600).grid(
            row=4, column=0, columnspan=2, sticky="w", pady=(3, 0),
        )
        ttk.Label(modes, textvariable=self.sample_text, style="Muted.TLabel", wraplength=600).grid(
            row=5, column=0, columnspan=2, sticky="w", pady=(2, 0),
        )

        actions = ttk.Frame(page)
        actions.grid(row=3, column=0, sticky="ew", pady=(9, 0))
        self.center_button = ttk.Button(actions, text="回正", command=lambda: self.worker.send("recenter"))
        self.center_button.pack(side="left", padx=(0, 5))
        self.pause_button = ttk.Button(actions, text="暂停输出", command=self.pause)
        self.pause_button.pack(side="left", padx=(0, 5))
        ttk.Button(actions, text="设置", command=self.open_settings).pack(side="left", padx=(0, 5))
        ttk.Button(actions, text="获取 Xbox 驱动", command=lambda: webbrowser.open(VIGEM_RELEASE)).pack(side="right")
        drive = ttk.Frame(page, padding=(14, 10), style="Card.TFrame")
        drive.grid(row=4, column=0, sticky="ew", pady=(9, 0))
        drive.columnconfigure(0, weight=1)
        ttk.Label(drive, text="Vive 驱动", style="Section.TLabel").grid(row=0, column=0, sticky="w")
        self.auto_box = ttk.Checkbutton(
            drive, text="自动修复登记", variable=self.repair_auto, state="disabled",
            command=lambda: self.driver_action("on" if self.repair_auto.get() else "off"),
        )
        self.auto_box.grid(row=0, column=1, sticky="e", padx=(0, 12))
        self.driver_button = ttk.Button(drive, text="登记驱动", state="disabled", command=self.change_driver)
        self.driver_button.grid(row=0, column=2, sticky="e", padx=(0, 6))
        self.repair_button = ttk.Button(drive, text="修复并启动 SteamVR", style="Accent.TButton",
                                        state="disabled", command=lambda: self.driver_action("repair"))
        self.repair_button.grid(row=0, column=3, sticky="e")
        self.driver_text.set("正在检查 SteamVR…")
        ttk.Label(drive, textvariable=self.driver_text, style="Muted.TLabel", wraplength=625).grid(
            row=1, column=0, columnspan=4, sticky="w", pady=(6, 0),
        )
        self.root.update_idletasks()
        width, height = max(730, page.winfo_reqwidth()), max(565, page.winfo_reqheight() + 27)
        self.root.geometry(f"{width}x{height}")
        self.root.minsize(width, height)

    def connect(self) -> None:
        index = self.device_choice.current()
        if 0 <= index < len(self.selection):
            self.worker.send("connect", self.selection[index].address)
            self.link_state = "connecting"
            self.update_controls()

    def refresh_devices(self) -> None:
        old_index = self.device_choice.current()
        old = self.selection[old_index].address if 0 <= old_index < len(self.selection) else None
        self.selection = [item for item in self.devices if item.recognized or self.show_all.get()]
        self.device_choice.configure(values=[
            f"{item.name}    {item.address}    " + (
                f"{item.rssi} dBm" if item.rssi is not None else "自动连接")
            for item in self.selection
        ])
        if self.selection:
            index = next((i for i, item in enumerate(self.selection) if item.address == old), 0)
            self.device_choice.current(index)
        else:
            self.device_choice.set("")
        self.update_controls()

    def switch(self) -> None:
        mode = Mode(self.mode.get())
        self.mode_hint.set(MODE_HINT[mode])
        self.recent_press = ""
        self.update_sample(self.last_report)
        self.worker.send("mode", mode)
        self.update_controls()

    def open_settings(self) -> None:
        if self.settings_window is not None and self.settings_window.winfo_exists():
            self.settings_window.lift()
            self.settings_window.focus_set()
            return
        self.settings_window = SettingsWindow(self.root, self.profiles, Mode(self.mode.get()), self.apply_profiles)

    def apply_profiles(self, profiles) -> None:
        save_profiles(profiles)
        self.profiles = dict(profiles)
        self.worker.send("profiles", self.profiles)
        self.recent_press = ""
        self.update_sample(self.last_report)

    def pause(self) -> None:
        self.paused = not self.paused
        self.pause_button.configure(text="恢复输出" if self.paused else "暂停输出")
        self.worker.send("pause", self.paused)
        self.update_controls()

    def update_controls(self) -> None:
        idle = self.link_state == "idle"
        active = self.link_state == "connected"
        self.scan_button.configure(state="normal" if idle else "disabled")
        self.connect_button.configure(state="normal" if idle and self.device_choice.current() >= 0 else "disabled")
        self.disconnect_button.configure(state="normal" if self.link_state in ("connecting", "connected", "scanning") else "disabled")
        self.center_button.configure(state="normal" if active and not self.paused and self.mode.get() != Mode.XBOX else "disabled")

    def update_driver(self, view: View) -> None:
        self.driver_view = view
        self.repair_auto.set(view.automatic)
        ready = view.registered is not None and not view.busy
        self.auto_box.configure(state="normal" if ready else "disabled")
        self.driver_button.configure(
            text="移除登记" if view.registered else "登记驱动",
            state="normal" if ready and (view.registered or not view.blocked) else "disabled",
        )
        self.repair_button.configure(
            text="修复并重启 SteamVR" if view.live.server else "修复并启动 SteamVR",
            state="normal" if ready and not view.blocked else "disabled",
        )
        self.driver_text.set(view.text)

    def change_driver(self) -> None:
        # Bind the command to what the user saw. The file can change between two clicks.
        self.driver_action("remove" if self.driver_view.registered else "add")

    def driver_action(self, action: str) -> None:
        for button in (self.driver_button, self.repair_button, self.auto_box):
            button.configure(state="disabled")
        self.driver_watch.send(action)

    def update_sample(self, report) -> None:
        self.last_report = report
        if report is None:
            self.previous_buttons = 0
            self.recent_press = ""
            self.sample_text.set("等待输入")
            return
        mode = Mode(self.mode.get())
        just_pressed = report.buttons & ~self.previous_buttons
        self.previous_buttons = report.buttons
        if just_pressed:
            physical = "、".join(label for mask, _, label in PHYSICAL_BUTTONS if just_pressed & mask)
            mapped = self.profiles[mode].active(just_pressed)
            labels = "、".join(label for key, label in ACTIONS[mode].items() if key in mapped) or "停用"
            self.recent_press = f"{physical} → {labels}"
        held = "、".join(label for mask, _, label in PHYSICAL_BUTTONS if report.buttons & mask) or "无"
        touch = f"{report.touch[0]}, {report.touch[1]}" if report.touch else "无"
        attitude = "有效" if report.attitude else "等待"
        current = f"按键  {held}    触摸  {touch}    姿态  {attitude}"
        if self.recent_press:
            current += f"\n最近按下  {self.recent_press}"
        self.sample_text.set(current)

    def poll(self) -> None:
        for _ in range(64):
            try:
                key, value = self.events.get_nowait()
            except Empty:
                break
            if key == "link":
                self.link_state, status = value
                self.link_text.set(status)
                self.update_controls()
            elif key == "history_error":
                self.link_text.set(value)
            elif key == "output":
                self.output_text.set(value)
            elif key == "devices":
                self.devices = value
                self.refresh_devices()
            elif key == "sample":
                self.update_sample(value)
            elif key == "driver":
                self.update_driver(value)
            elif key == "stopped":
                self.root.destroy()
                return
        if self.closing and time.monotonic() >= self.closing:
            self.root.destroy()
            return
        self.root.after(50, self.poll)

    def close(self) -> None:
        if not self.start_worker:
            self.root.destroy()
            return
        if not self.closing:
            self.link_text.set("正在释放控制器输出")
            self.closing = time.monotonic() + 5.5
            self.driver_watch.send("stop")
            self.worker.send("close")


def check_bundle(log: Path, ui: bool) -> None:
    from bleak.backends.winrt.client import BleakClientWinRT
    from bleak.backends.winrt.scanner import BleakScannerWinRT

    library = ctypes.CDLL(str(ROOT / "third_party" / "vigem" / "ViGEmClient.dll"))
    assert library.vigem_target_x360_update
    assert ctypes.sizeof(Input) == 40
    assert driver_ready(), f"Missing native driver under {DRIVER}"
    if ui:
        window = tk.Tk()
        app = ControllerWindow(window, start_worker=False)
        app.update_driver(View(True, True, RuntimeStatus(1, True, 1), "已登记 · SteamVR 已加载 CF20 驱动"))
        app.sample_text.set("按键  无    触摸  无    姿态  有效\n最近按下  扳机 → 扳机（点选）")
        window.update_idletasks()
        assert app.auto_connect_box.winfo_ismapped()
        assert app.repair_auto.get()
        assert app.repair_button.cget("text") == "修复并重启 SteamVR"
        assert app.repair_button.winfo_rootx() + app.repair_button.winfo_width() <= window.winfo_rootx() + window.winfo_width()
        assert app.repair_button.winfo_rooty() + app.repair_button.winfo_height() < window.winfo_rooty() + window.winfo_height()
        app.open_settings()
        window.update_idletasks()
        assert len(app.settings_window.fields) == 6
        app.settings_window.destroy()
        window.destroy()
    log.write_text(json.dumps({
        "python": sys.version.split()[0],
        "bluetooth": [BleakClientWinRT.__name__, BleakScannerWinRT.__name__],
        "vigem_client": "loaded",
        "steamvr_driver": "present",
        "driver_repair": "0.1.1",
        "auto_connect": "0.1.2",
        "ui": "rendered" if ui else "skipped",
        "settings_panel": "rendered" if ui else "skipped",
    }, ensure_ascii=False, indent=2), encoding="utf-8")


def main() -> None:
    if len(sys.argv) == 3 and sys.argv[1] in ("--self-test", "--ui-test"):
        path = Path(sys.argv[2])
        try:
            check_bundle(path, sys.argv[1] == "--ui-test")
        except Exception as error:
            path.write_text(f"{type(error).__name__}: {error}", encoding="utf-8")
            raise
        return

    # --hand right|left selects which SteamVR controller this instance drives.
    # Two instances can run side by side, one per physical CF20, and the native
    # driver registers a left and a right Vive controller accordingly.
    hand = HAND_RIGHT
    args = sys.argv[1:]
    if "--hand" in args:
        index = args.index("--hand")
        if index + 1 < len(args):
            hand = HAND_LEFT if args[index + 1].lower() in ("left", "l", "1") else HAND_RIGHT

    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.CreateMutexW.argtypes = (ctypes.c_void_p, ctypes.c_int, ctypes.c_wchar_p)
    kernel.CreateMutexW.restype = ctypes.c_void_p
    kernel.CloseHandle.argtypes = (ctypes.c_void_p,)
    mutex_name = "Local\\CF20Controller." + ("Left" if hand == HAND_LEFT else "Right")
    instance = kernel.CreateMutexW(None, False, mutex_name)
    if instance and ctypes.get_last_error() == 183:
        label = HAND_NAMES.get(hand, "右手")
        ctypes.windll.user32.MessageBoxW(0, label + " CF20 控制器已打开。", "CF20 控制器", 0x40)
        kernel.CloseHandle(instance)
        return
    try:
        try:
            ctypes.windll.user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
        except AttributeError:
            pass
        root = tk.Tk()
        ControllerWindow(root, hand=hand)
        root.mainloop()
    finally:
        if instance:
            kernel.CloseHandle(instance)


if __name__ == "__main__":
    main()
