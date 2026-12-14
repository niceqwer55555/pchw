"""Mouse output through Win32, with all pressed buttons released on shutdown."""

from ctypes import POINTER, Structure, Union, byref, c_size_t, sizeof, WinDLL, get_last_error
from ctypes.wintypes import DWORD, LONG, POINT


class MouseInput(Structure):
    _fields_ = [
        ("dx", LONG), ("dy", LONG), ("data", DWORD), ("flags", DWORD),
        ("time", DWORD), ("extra", c_size_t),
    ]


class InputData(Union):
    _fields_ = [("mouse", MouseInput)]


class Input(Structure):
    _fields_ = [("kind", DWORD), ("data", InputData)]


BUTTONS = {"left": (0x02, 0x04, 0), "right": (0x08, 0x10, 0), "middle": (0x20, 0x40, 0), "back": (0x80, 0x100, 1)}


class WinMouse:
    def __init__(self):
        self.api = WinDLL("user32", use_last_error=True)
        # Only the mouse union is needed. On Windows x64 this still has the full INPUT size.
        self.api.SendInput.argtypes = (DWORD, POINTER(Input), LONG)
        self.api.SendInput.restype = DWORD
        self.api.GetCursorPos.argtypes = (POINTER(POINT),)
        self.api.SetCursorPos.argtypes = (LONG, LONG)
        self.held: set[str] = set()

    def _send(self, flag: int, data: int = 0) -> None:
        event = Input(0, InputData(mouse=MouseInput(0, 0, data & 0xFFFFFFFF, flag, 0, 0)))
        if self.api.SendInput(1, byref(event), sizeof(event)) != 1:
            raise OSError(get_last_error(), "Windows 拒绝鼠标输入")

    def button(self, name: str, pressed: bool) -> None:
        if pressed == (name in self.held):
            return
        down, up, data = BUTTONS[name]
        self._send(down if pressed else up, data)
        if pressed:
            self.held.add(name)
        else:
            self.held.discard(name)

    def scroll(self, steps: int) -> None:
        self._send(0x800, steps * 120)

    def move(self, dx: int, dy: int) -> None:
        position = POINT()
        if self.api.GetCursorPos(byref(position)):
            self.api.SetCursorPos(position.x + dx, position.y + dy)

    def center(self) -> None:
        self.api.SetCursorPos(self.api.GetSystemMetrics(0) // 2, self.api.GetSystemMetrics(1) // 2)

    def width(self) -> int:
        return self.api.GetSystemMetrics(0)

    def close(self) -> None:
        for name in tuple(self.held):
            try:
                self.button(name, False)
            except OSError:
                pass
