"""User-mode connection to the installed ViGEmBus Xbox 360 driver."""

from ctypes import CDLL, Structure, c_int16, c_uint8, c_uint16, c_uint32, c_void_p
from pathlib import Path

from .paths import ROOT

SUCCESS = 0x20000000


class XboxReport(Structure):
    _fields_ = [
        ("buttons", c_uint16),
        ("lt", c_uint8),
        ("rt", c_uint8),
        ("lx", c_int16),
        ("ly", c_int16),
        ("rx", c_int16),
        ("ry", c_int16),
    ]


class XboxDevice:
    def __init__(self, library: Path = ROOT / "third_party" / "vigem" / "ViGEmClient.dll"):
        try:
            self.api = CDLL(str(library))
        except OSError as error:
            raise RuntimeError("虚拟 Xbox 客户端库缺失或无法加载。请保留项目的 third_party 文件夹。") from error
        self._configure()
        self.client = self.api.vigem_alloc()
        self.target = None
        self.connected = False
        self.added = False
        try:
            if not self.client:
                raise RuntimeError("无法分配 ViGEm 客户端。")
            code = self.api.vigem_connect(self.client)
            if code != SUCCESS:
                raise RuntimeError(f"Xbox 模式需要可用的 ViGEmBus 驱动。连接代码 0x{code:08X}。")
            self.connected = True
            self.target = self.api.vigem_target_x360_alloc()
            if not self.target:
                raise RuntimeError("无法创建 Xbox 360 手柄。")
            code = self.api.vigem_target_add(self.client, self.target)
            if code != SUCCESS:
                raise RuntimeError(f"无法登记虚拟 Xbox 手柄，代码 0x{code:08X}。")
            self.added = True
        except Exception:
            self.close()
            raise

    def _configure(self) -> None:
        api = self.api
        api.vigem_alloc.argtypes = []
        api.vigem_alloc.restype = c_void_p
        api.vigem_free.argtypes = [c_void_p]
        api.vigem_free.restype = None
        api.vigem_connect.argtypes = [c_void_p]
        api.vigem_connect.restype = c_uint32
        api.vigem_disconnect.argtypes = [c_void_p]
        api.vigem_disconnect.restype = None
        api.vigem_target_x360_alloc.argtypes = []
        api.vigem_target_x360_alloc.restype = c_void_p
        api.vigem_target_free.argtypes = [c_void_p]
        api.vigem_target_free.restype = None
        api.vigem_target_add.argtypes = [c_void_p, c_void_p]
        api.vigem_target_add.restype = c_uint32
        api.vigem_target_remove.argtypes = [c_void_p, c_void_p]
        api.vigem_target_remove.restype = c_uint32
        api.vigem_target_x360_update.argtypes = [c_void_p, c_void_p, XboxReport]
        api.vigem_target_x360_update.restype = c_uint32

    def update(self, report: XboxReport) -> None:
        code = self.api.vigem_target_x360_update(self.client, self.target, report)
        if code != SUCCESS:
            raise RuntimeError(f"虚拟 Xbox 输入提交失败，代码 0x{code:08X}。")

    def close(self) -> None:
        if self.added:
            self.api.vigem_target_x360_update(self.client, self.target, XboxReport())
            self.api.vigem_target_remove(self.client, self.target)
            self.added = False
        if self.target:
            self.api.vigem_target_free(self.target)
            self.target = None
        if self.connected:
            self.api.vigem_disconnect(self.client)
            self.connected = False
        if self.client:
            self.api.vigem_free(self.client)
            self.client = None
