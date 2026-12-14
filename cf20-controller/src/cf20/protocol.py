"""Packets and controller coordinates shared by all four output modes."""

from dataclasses import dataclass
import math
import struct

SERVICE = "622f5b2a-60da-4484-929a-69e3a9140258"
NOTIFY = "ffb4a651-c224-420b-a134-13d3aba313fb"
NAMES = ("testmotion", "huawei controller", "huawei cf20", "cf20")

TRIGGER = 0x01
PAD = 0x02
VOLUME_DOWN = 0x04
VOLUME_UP = 0x08
HOME = 0x10
BACK = 0x20

Quat = tuple[float, float, float, float]
IDENTITY: Quat = (1.0, 0.0, 0.0, 0.0)

VIVE_HOST = ("127.0.0.1", 47620)

# Hand slots. A single CF20 keeps the historical right-hand identity so the
# original single-controller driver and saved settings keep working unchanged.
# Multi-controller setups assign each physical CF20 a distinct slot; the native
# driver registers one SteamVR controller per slot it sees on the wire.
HAND_RIGHT = 0  # 右手（默认，兼容旧单手柄）
HAND_LEFT = 1   # 左手
HAND_MAX = 2    # 最多两只（左右手）
HAND_NAMES = {HAND_RIGHT: "右手", HAND_LEFT: "左手"}

def valid_hand(hand) -> bool:
    return isinstance(hand, int) and 0 <= hand < HAND_MAX

# Frame/ACK keep their original 48/16-byte size. The old 16-bit `reserved`
# field is split into `hand` + `reserved`, so this is wire-compatible with the
# original single-controller driver (which always uses hand=0, reserved=0).
FRAME = struct.Struct("<4sBBBBIIII6f")   # magic,ver,flags,hand,reserved,session,seq,buttons,recenter,pose6
ACK = struct.Struct("<4sBBBBII")          # magic,ver,flags,hand,reserved,session,seq
ACTIVE, POSE_VALID, TOUCHING = 1, 2, 4
ACK_DEVICE, ACK_TRACKING = 1, 2

ORIENTATION = struct.Struct(">4h")


@dataclass(frozen=True, slots=True)
class Report:
    buttons: int
    attitude: Quat | None
    touch: tuple[int, int] | None
    # Which physical controller produced this report. BLE packets carry no
    # identity, so the connection layer stamps it. Defaults to the right slot
    # to stay backward compatible with all existing callers and tests.
    hand: int = HAND_RIGHT


def decode(packet: bytes | bytearray) -> Report | None:
    if len(packet) != 20 or packet[0] & 0xC0 != 0xC0:
        return None
    components = ORIENTATION.unpack_from(packet, 1)
    length = math.sqrt(sum(component * component for component in components))
    quaternion = tuple(component / length for component in components) if length >= 16384 else None
    contact = (packet[15], packet[16])
    return Report(packet[0] & 63, quaternion, contact if any(contact) else None)


def is_cf20(name: str, services: list[str]) -> bool:
    return name.strip().casefold().startswith(NAMES) or SERVICE in {uuid.lower() for uuid in services}


def relative(attitude: Quat, origin: Quat) -> Quat:
    """Express the current body rotation in the calibrated CF20 axes."""
    w, x, y, z = origin
    a, b, c, d = attitude
    return (
        w * a + x * b + y * c + z * d,
        w * b - x * a - y * d + z * c,
        w * c + x * d - y * a - z * b,
        w * d - x * c + y * b - z * a,
    )


def steam_axes(attitude: Quat) -> Quat:
    # CF20 axes are forward/right/down. OpenVR axes are right/up/backwards.
    w, x, y, z = attitude
    return w, y, -z, -x


def pointing_angles(attitude: Quat) -> tuple[float, float]:
    """Yaw right and pitch up, independent of roll around the controller."""
    w, x, y, z = attitude
    forward = 1 - 2 * (y * y + z * z)
    right = 2 * (x * y + w * z)
    up = 2 * (w * y - x * z)
    return math.atan2(right, forward), math.atan2(up, math.hypot(forward, right))


def clamp(value: float, low: float, high: float) -> float:
    return max(low, min(high, value))


def touch_axes(touch: tuple[int, int] | None) -> tuple[float, float]:
    if touch is None:
        return 0.0, 0.0
    x, y = touch
    return clamp((x - 132) / 122, -1, 1), clamp((138.5 - y) / 106.5, -1, 1)


def adjustable_steam_pose(
    attitude: Quat, *, flip_horizontal: bool, flip_vertical: bool, sensitivity: float
) -> Quat:
    """Adjust local yaw and pitch while preserving the CF20's measured roll."""
    vr_pose = steam_axes(attitude)
    if not flip_horizontal and not flip_vertical and sensitivity == 1.0:
        return vr_pose

    w, x, y, z = vr_pose
    horizontal = 2 * (x * z + w * y)
    elevation = 2 * (w * x - y * z)
    forward = 1 - 2 * (x * x + y * y)
    yaw = math.atan2(horizontal, forward)
    pitch = math.atan2(elevation, math.hypot(horizontal, forward))
    roll = math.atan2(2 * (x * y + w * z), 1 - 2 * (x * x + z * z))

    # Gain is exact near neutral and tapers near ±180° yaw and ±90° pitch.
    # Keeping their endpoints avoids jumps when the horizontal angle wraps.
    half_yaw = math.atan2(sensitivity * math.sin(yaw / 2), math.cos(yaw / 2))
    half_pitch = 0.5 * math.atan2(sensitivity * math.sin(pitch), math.cos(pitch))
    if flip_horizontal:
        half_yaw = -half_yaw
    if flip_vertical:
        half_pitch = -half_pitch
    cy, sy = math.cos(half_yaw), math.sin(half_yaw)
    cp, sp = math.cos(half_pitch), math.sin(half_pitch)
    cr, sr = math.cos(roll / 2), math.sin(roll / 2)
    return (
        cy * cp * cr + sy * sp * sr,
        cy * sp * cr + sy * cp * sr,
        sy * cp * cr - cy * sp * sr,
        cy * cp * sr - sy * sp * cr,
    )


# --- Vive loopback frame helpers -------------------------------------------
# These mirror the native driver's C struct exactly. They live here so the
# output layer and the offline tests share one definition of the wire format.

def build_frame(flags, hand, session, sequence, buttons, recenter, attitude, touch):
    """Pack one 48-byte frame. `hand` is clamped to a valid slot."""
    if not valid_hand(hand):
        hand = HAND_RIGHT
    x, y = touch_axes(touch)
    return FRAME.pack(
        b"CF20", 1, flags, hand, 0, session, sequence, buttons, recenter,
        *attitude, x, y,
    )


def parse_ack(packet):
    """Return (hand, flags, session) for a matching C20A ack, else None."""
    if len(packet) != ACK.size:
        return None
    magic, version, flags, hand, reserved, session, sequence = ACK.unpack(packet)
    if magic != b"C20A" or version != 1 or not valid_hand(hand):
        return None
    return hand, flags, session
