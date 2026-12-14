"""Read-only checks for the SteamVR server and the CF20 loopback listener."""

import ctypes as c
from ctypes import wintypes as w
from dataclasses import dataclass
import socket
import struct

from .protocol import VIVE_HOST


@dataclass(frozen=True)
class RuntimeStatus:
    server: int = 0
    starting: bool = False
    listener: int = 0

    @property
    def online(self) -> bool:
        return bool(self.server and self.server == self.listener)


class _Entry(c.Structure):
    _fields_ = [
        ("size", w.DWORD), ("usage", w.DWORD), ("pid", w.DWORD),
        ("heap", c.c_size_t), ("module", w.DWORD), ("threads", w.DWORD),
        ("parent", w.DWORD), ("priority", w.LONG), ("flags", w.DWORD),
        ("name", w.WCHAR * 260),
    ]


def _runtime_pids():
    kernel = c.WinDLL("kernel32", use_last_error=True)
    kernel.CreateToolhelp32Snapshot.argtypes = (w.DWORD, w.DWORD)
    kernel.CreateToolhelp32Snapshot.restype = w.HANDLE
    kernel.CloseHandle.argtypes = (w.HANDLE,)
    for func in (kernel.Process32FirstW, kernel.Process32NextW):
        func.argtypes = (w.HANDLE, c.POINTER(_Entry))
        func.restype = w.BOOL
    snapshot = kernel.CreateToolhelp32Snapshot(2, 0)
    if snapshot == w.HANDLE(-1).value:
        raise c.WinError(c.get_last_error())
    try:
        proc = _Entry()
        proc.size = c.sizeof(proc)
        if not kernel.Process32FirstW(snapshot, c.byref(proc)):
            raise c.WinError(c.get_last_error())
        server, starting = 0, False
        while True:
            name = proc.name.lower()
            if name == "vrserver.exe":
                server = proc.pid
            elif name in ("vrstartup.exe", "vrmonitor.exe"):
                starting = True
            if not kernel.Process32NextW(snapshot, c.byref(proc)):
                return server, starting
    finally:
        kernel.CloseHandle(snapshot)


def _listener_pid():
    # Query the owning PID without ever binding the driver's port or injecting input.
    query = c.WinDLL("iphlpapi").GetExtendedUdpTable
    query.argtypes = (w.LPVOID, c.POINTER(w.DWORD), w.BOOL, w.ULONG, c.c_int, w.ULONG)
    query.restype = w.DWORD
    size = w.DWORD(4096)
    for _ in range(3):
        buf = c.create_string_buffer(size.value)
        code = query(buf, c.byref(size), False, socket.AF_INET, 1, 0)  # UDP_TABLE_OWNER_PID
        if code == 122:  # ERROR_INSUFFICIENT_BUFFER
            continue
        if code:
            raise c.WinError(code)
        count, = struct.unpack_from("<I", buf)
        for i in range(count):
            address, port, pid = struct.unpack_from("<4sII", buf, 4 + i * 12)
            if (socket.inet_ntoa(address), socket.ntohs(port & 0xffff)) == VIVE_HOST:
                return pid
        return 0
    raise c.WinError(122)


def runtime_status():
    server, starting = _runtime_pids()
    return RuntimeStatus(server, starting, _listener_pid())
