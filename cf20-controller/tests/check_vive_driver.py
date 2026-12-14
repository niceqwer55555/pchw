"""Load the built DLL and exercise its OpenVR ABI against a local test host."""

import ctypes as c
from pathlib import Path
import sys
import time

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "src"))

from cf20.outputs import ViveOutput
from cf20.protocol import BACK, HOME, IDENTITY, PAD, Report, TRIGGER

PTR, INT, UINT, U64 = c.c_void_p, c.c_int, c.c_uint32, c.c_uint64
INDEX = 5
SERIES = (c.c_double * 3)


class Quaternion(c.Structure):
    _fields_ = [("w", c.c_double), ("x", c.c_double), ("y", c.c_double), ("z", c.c_double)]


class Pose(c.Structure):
    _fields_ = [
        ("offset", c.c_double),
        ("world", Quaternion), ("worldTranslation", SERIES),
        ("head", Quaternion), ("headTranslation", SERIES),
        ("position", SERIES), ("velocity", SERIES), ("acceleration", SERIES),
        ("rotation", Quaternion),
        ("angularVelocity", SERIES), ("angularAcceleration", SERIES),
        ("result", INT), ("valid", c.c_bool), ("drift", c.c_bool),
        ("headModel", c.c_bool), ("connected", c.c_bool),
    ]


class RawPose(c.Structure):
    _fields_ = [
        ("matrix", (c.c_float * 4) * 3), ("velocity", c.c_float * 3),
        ("angular", c.c_float * 3), ("result", INT), ("valid", c.c_bool),
        ("connected", c.c_bool),
    ]


class Property(c.Structure):
    _fields_ = [
        ("prop", INT), ("write", INT), ("setError", INT), ("buffer", PTR),
        ("size", UINT), ("tag", UINT), ("error", INT),
    ]


def function(object_pointer, index, result_type, *arguments):
    table = c.cast(object_pointer, c.POINTER(c.POINTER(PTR))).contents
    return c.WINFUNCTYPE(result_type, PTR, *arguments)(table[index])


class Interface:
    def __init__(self, functions):
        self.callbacks = [
            c.WINFUNCTYPE(result, PTR, *args)(callback) if callback else None
            for result, args, callback in functions
        ]
        self.table = (PTR * len(self.callbacks))(
            *(c.cast(callback, PTR).value if callback else None for callback in self.callbacks)
        )
        self.record = (PTR * 1)(c.addressof(self.table))
        self.address = c.addressof(self.record)


class TestHost:
    def __init__(self):
        self.inputs = {}
        self.updates = {}
        self.properties = {}
        self.poses = []
        self.messages = []
        self.added = []
        self.hmd_online = True
        log = Interface([(None, (c.c_char_p,), self.log)])
        host = Interface([
            (c.c_bool, (c.c_char_p, INT, PTR), self.add_controller),
            (None, (UINT, c.POINTER(Pose), UINT), self.update_pose),
            (None, (), None),
            (None, (), None),
            (None, (), None),
            (None, (), None),
            (None, (c.c_float, c.POINTER(RawPose), UINT), self.hmd_pose),
        ])
        properties = Interface([
            (None, (), None),
            (INT, (U64, c.POINTER(Property), UINT), self.write_property),
            (None, (), None),
            (U64, (UINT,), lambda _, index: index + 100),
        ])
        inputs = Interface([
            (INT, (U64, c.c_char_p, c.POINTER(U64)), self.create),
            (INT, (U64, c.c_bool, c.c_double), self.update_input),
            (INT, (U64, c.c_char_p, c.POINTER(U64), INT, INT), self.create),
            (INT, (U64, c.c_float, c.c_double), self.update_input),
            (INT, (U64, c.c_char_p, c.POINTER(U64)), self.create),
        ])
        self.interfaces = dict(zip(
            (b"IVRServerDriverHost_006", b"IVRProperties_001", b"IVRDriverInput_004", b"IVRDriverLog_001"),
            (host, properties, inputs, log),
        ))
        self.context = Interface([
            (PTR, (c.c_char_p, c.POINTER(INT)), self.get_interface),
            (U64, (), lambda _: 1),
        ])

    def get_interface(self, _, name, error):
        match = self.interfaces.get(name)
        if error:
            error[0] = 0 if match else 105
        return match.address if match else None

    def log(self, _, message):
        self.messages.append(message.decode())

    def add_controller(self, _, name, device_class, controller):
        status = function(controller, 0, INT, UINT)(controller, INDEX)
        self.added.append((name.decode(), device_class, status))
        return status == 0

    def update_pose(self, _, index, pose, size):
        self.poses.append((index, size, Pose.from_buffer_copy(pose.contents)))

    def hmd_pose(self, _, predicted, destination, count):
        if not count:
            return
        result = RawPose()
        for axis, origin in enumerate((1.0, 1.7, 2.0)):
            result.matrix[axis][axis] = 1.0
            result.matrix[axis][3] = origin
        result.valid = result.connected = self.hmd_online
        result.result = 200
        destination[0] = result

    def write_property(self, _, container, values, count):
        for prop in values[:count]:
            payload = c.string_at(prop.buffer, prop.size)
            self.properties[prop.prop] = payload
        return 0

    def create(self, _, container, path, handle, *scalar):
        number = len(self.inputs) + 1
        self.inputs[number] = path.decode()
        handle[0] = number
        return 0

    def update_input(self, _, handle, value, time_offset):
        self.updates[self.inputs[handle]] = value
        return 0


def check():
    dll = c.CDLL(str(ROOT / "driver" / "cf20vive" / "bin" / "win64" / "driver_cf20vive.dll"))
    dll.HmdDriverFactory.argtypes = (c.c_char_p, c.POINTER(INT))
    dll.HmdDriverFactory.restype = PTR
    error = INT(-1)
    assert not dll.HmdDriverFactory(b"InvalidInterface", c.byref(error)) and error.value == 105
    provider = dll.HmdDriverFactory(b"IServerTrackedDeviceProvider_004", c.byref(error))
    assert provider and error.value == 0
    host = TestHost()
    initialize = function(provider, 0, INT, PTR)
    cleanup = function(provider, 1, None)
    versions = function(provider, 2, c.POINTER(c.c_char_p))
    frame = function(provider, 3, None)
    assert initialize(provider, host.context.address) == 0, host.messages
    output = None
    try:
        names = versions(provider)
        assert b"IServerTrackedDeviceProvider_004" in [names[i] for i in range(12)]
        frame(provider)
        assert not host.added

        statuses = []
        output = ViveOutput(statuses.append)
        output.report(Report(TRIGGER | PAD | HOME | BACK, IDENTITY, (200, 50)), time.monotonic())
        frame(provider)
        output.tick(time.monotonic())
        assert host.added == [("CF20-VIVE-RIGHT", 2, 0)], host.added
        assert b"vive_controller\x00" in host.properties.values()
        assert b"{htc}/input/vive_controller_profile.json\x00" in host.properties.values()
        idx, size, pose = host.poses[-1]
        assert idx == INDEX and size == c.sizeof(Pose) and pose.valid and pose.connected
        assert abs(pose.position[0] - 1.23) < 1e-5 and abs(pose.position[2] - 1.66) < 1e-5
        assert pose.rotation.w == 1
        assert any("姿态有效" in item for item in statuses), statuses
        for name in ("/input/trigger/click", "/input/system/click", "/input/application_menu/click",
                     "/input/trackpad/touch", "/input/trackpad/click"):
            assert host.updates[name] is True, name
        assert host.updates["/input/trigger/value"] == 1
        assert host.updates["/input/trackpad/x"] > 0 and host.updates["/input/trackpad/y"] > 0

        host.hmd_online = False
        frame(provider)
        assert host.poses[-1][2].connected and not host.poses[-1][2].valid
        host.hmd_online = True
        frame(provider)
        assert host.poses[-1][2].valid

        output.close()
        output = None
        frame(provider)
        assert not host.poses[-1][2].connected
        assert host.updates["/input/trigger/click"] is False and host.updates["/input/system/click"] is False

        output = ViveOutput(statuses.append)
        output.report(Report(TRIGGER, IDENTITY, None), time.monotonic())
        frame(provider)
        assert len(host.added) == 1 and host.poses[-1][2].valid
        time.sleep(0.9)
        frame(provider)
        assert not host.poses[-1][2].connected and host.updates["/input/trigger/value"] == 0
        print("OpenVR ABI, Vive registration, pose, input, mode exit and timeout passed.")
    finally:
        if output is not None:
            output.close()
        cleanup(provider)


if __name__ == "__main__":
    check()
