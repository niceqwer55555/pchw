"""Settings editor for the four output modes."""

import tkinter as tk
from tkinter import ttk

from .settings import (
    ACTIONS, MAX_SENSITIVITY, MIN_SENSITIVITY, MODE_NAMES, PHYSICAL_BUTTONS,
    Mode, Profile, default_profile,
)


class SettingsWindow(tk.Toplevel):
    def __init__(self, parent, profiles: dict[Mode, Profile], current: Mode, save):
        super().__init__(parent)
        self.title("CF20 设置")
        self.transient(parent)
        self.resizable(True, False)
        self.minsize(515, 0)
        self.configure(background="#edf2f8")
        self.drafts = dict(profiles)
        self.mode = current
        self.save = save

        self.horizontal = tk.BooleanVar(self)
        self.vertical = tk.BooleanVar(self)
        self.sensitivity = tk.DoubleVar(self)
        self.scale_label = tk.StringVar(self)
        self.direction_hint = tk.StringVar(self)
        self.message = tk.StringVar(self)
        self.fields: list[ttk.Combobox] = []

        page = ttk.Frame(self, padding=(16, 14))
        page.pack(fill="both", expand=True)
        page.columnconfigure(0, weight=1)

        choose = ttk.Frame(page)
        choose.grid(row=0, column=0, sticky="ew", pady=(0, 9))
        ttk.Label(choose, text="要修改的模式").pack(side="left", padx=(0, 10))
        self.modes = ttk.Combobox(choose, values=list(MODE_NAMES.values()), state="readonly", width=22)
        self.modes.pack(side="left")
        self.modes.current(list(Mode).index(current))
        self.modes.bind("<<ComboboxSelected>>", self.switch_mode)

        direction = ttk.Frame(page, style="Card.TFrame", padding=(12, 9))
        direction.grid(row=1, column=0, sticky="ew")
        direction.columnconfigure(1, weight=1)
        ttk.Label(direction, textvariable=self.direction_hint, style="Section.TLabel").grid(
            row=0, column=0, columnspan=3, sticky="w",
        )
        ttk.Checkbutton(direction, text="左右翻转", variable=self.horizontal).grid(row=1, column=0, sticky="w")
        ttk.Checkbutton(direction, text="上下翻转", variable=self.vertical).grid(row=1, column=1, sticky="w")
        ttk.Label(direction, text="灵敏度", style="Card.TLabel").grid(row=2, column=0, sticky="w", padx=(0, 10))
        ttk.Scale(
            direction, from_=MIN_SENSITIVITY, to=MAX_SENSITIVITY, variable=self.sensitivity,
            command=self.update_scale,
        ).grid(row=2, column=1, sticky="ew", pady=(6, 0))
        ttk.Label(direction, textvariable=self.scale_label, width=7, style="Card.TLabel").grid(
            row=2, column=2, sticky="e", padx=(8, 0),
        )

        keys = ttk.Frame(page, style="Card.TFrame", padding=(12, 9))
        keys.grid(row=2, column=0, sticky="ew", pady=(9, 0))
        keys.columnconfigure(1, weight=1)
        ttk.Label(keys, text="按键自定义", style="Section.TLabel").grid(row=0, column=0, columnspan=2, sticky="w")
        for row, (_, _, name) in enumerate(PHYSICAL_BUTTONS, 1):
            ttk.Label(keys, text=name, style="Card.TLabel").grid(row=row, column=0, sticky="w", padx=(0, 18))
            field = ttk.Combobox(keys, state="readonly", width=26)
            field.grid(row=row, column=1, sticky="ew", pady=(4, 0))
            self.fields.append(field)

        footer = ttk.Frame(page)
        footer.grid(row=3, column=0, sticky="ew", pady=(10, 0))
        ttk.Button(footer, text="恢复本模式默认", command=self.reset).pack(side="left")
        ttk.Button(footer, text="关闭", command=self.destroy).pack(side="right")
        ttk.Button(footer, text="应用并保存", style="Accent.TButton", command=self.apply).pack(side="right", padx=5)
        ttk.Label(page, textvariable=self.message, wraplength=470).grid(row=4, column=0, sticky="w", pady=(6, 0))
        self.load_profile(self.drafts[current])
        self.bind("<Escape>", lambda _: self.destroy())

    def update_scale(self, value=None) -> None:
        self.scale_label.set(f"{self.sensitivity.get():.2f}×")

    def load_profile(self, profile: Profile) -> None:
        self.horizontal.set(profile.flip_horizontal)
        self.vertical.set(profile.flip_vertical)
        self.sensitivity.set(profile.sensitivity)
        self.update_scale()
        self.direction_hint.set("体感方向" if self.mode in (Mode.VIVE, Mode.AIR) else "触摸板方向")
        actions = ACTIONS[self.mode]
        for field, action in zip(self.fields, profile.bindings):
            field.configure(values=list(actions.values()))
            field.set(actions[action])

    def record(self) -> None:
        actions = {label: key for key, label in ACTIONS[self.mode].items()}
        self.drafts[self.mode] = Profile(
            self.horizontal.get(),
            self.vertical.get(),
            round(self.sensitivity.get(), 2),
            tuple(actions[field.get()] for field in self.fields),
        )

    def switch_mode(self, _event) -> None:
        self.record()
        self.mode = tuple(Mode)[self.modes.current()]
        self.load_profile(self.drafts[self.mode])

    def reset(self) -> None:
        self.load_profile(default_profile(self.mode))
        self.message.set("已恢复本模式的默认选项。点「应用并保存」生效。")

    def apply(self) -> None:
        self.record()
        try:
            self.save(self.drafts)
        except OSError as error:
            self.message.set(f"保存设置失败。{error}")
        else:
            self.message.set("已保存。手柄可以继续使用。")
