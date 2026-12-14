from dataclasses import replace
import math
from pathlib import Path
import sys
from tempfile import TemporaryDirectory
import time
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "src"))

from cf20 import outputs, protocol
from cf20.settings import Mode, decode_profile, default_profile, read_profiles, save_profiles


class Preferences(unittest.TestCase):
    def test_settings_round_trip_preserves_each_mode(self):
        with TemporaryDirectory() as temporary:
            path = Path(temporary) / "settings" / "settings.json"
            profiles = read_profiles(path)
            self.assertTrue(profiles[Mode.VIVE].flip_horizontal)
            self.assertFalse(profiles[Mode.AIR].flip_horizontal)
            profiles[Mode.XBOX] = replace(
                profiles[Mode.XBOX],
                flip_vertical=True, sensitivity=2.15,
                bindings=("view", "rt", "a", "b", "lb", "rb"),
            )
            save_profiles(profiles, path)
            self.assertEqual(read_profiles(path), profiles)
            self.assertEqual(list(path.parent.iterdir()), [path])

    def test_bad_fields_fall_back_safely(self):
        for gain in (None, True, float("nan"), 10**400):
            p = decode_profile(Mode.VIVE, {
                "flip_vertical": "yes", "sensitivity": gain,
                "bindings": {"pad": ["x"], "back": "unknown", "home": "recenter"},
            })
            self.assertFalse(p.flip_vertical)
            self.assertEqual(p.sensitivity, 1)
            self.assertEqual(p.active(protocol.PAD), frozenset({"pad"}))
            self.assertEqual(p.active(protocol.HOME), frozenset({"recenter"}))

    def test_pose_flip_and_gain(self):
        angle = math.radians(22)
        yaw = (math.cos(angle / 2), 0., 0., math.sin(angle / 2))
        pitch = (math.cos(angle / 2), 0., math.sin(angle / 2), 0.)
        original = protocol.steam_axes(yaw)
        mirrored = protocol.adjustable_steam_pose(yaw, flip_horizontal=True, flip_vertical=False, sensitivity=1)
        self.assertAlmostEqual(original[2], -mirrored[2])
        original_up = protocol.steam_axes(pitch)
        mirrored_up = protocol.adjustable_steam_pose(pitch, flip_horizontal=False, flip_vertical=True, sensitivity=1)
        self.assertAlmostEqual(original_up[1], -mirrored_up[1])
        gained = protocol.adjustable_steam_pose(yaw, flip_horizontal=False, flip_vertical=False, sensitivity=2)
        self.assertGreater(abs(gained[2]), abs(original[2]))
        self.assertAlmostEqual(sum(part * part for part in gained), 1)


class FakeDatagram:
    def __init__(self, *args):
        self.frames = []

    def bind(self, address):
        pass

    def setblocking(self, value):
        pass

    def recvfrom(self, size):
        raise BlockingIOError

    def sendto(self, message, address):
        self.frames.append(protocol.FRAME.unpack(message))

    def close(self):
        pass


class OutputMapping(unittest.TestCase):
    def test_vive_outputs_default_and_remapped_actions(self):
        for profile, mask in (
            (default_profile(Mode.VIVE), protocol.PAD),
            (replace(default_profile(Mode.VIVE), bindings=("trigger", "trigger", "menu", "system", "recenter", "grip")),
             protocol.TRIGGER),
        ):
            with self.subTest(mask=mask), patch.object(outputs.socket, "socket", FakeDatagram):
                vive = outputs.ViveOutput(lambda _: None, profile)
                now = time.monotonic()
                # FRAME fields: magic, ver, flags, hand, reserved, session,
                # sequence, buttons, recenter, w,x,y,z,touchX,touchY.
                BUTTONS = 7
                vive.report(protocol.Report(protocol.PAD, protocol.IDENTITY, (200, 80)), now)
                self.assertEqual(vive.socket.frames[-1][BUTTONS], mask)
                self.assertEqual(vive.socket.frames[-1][3], protocol.HAND_RIGHT)
                vive.report(protocol.Report(0, protocol.IDENTITY, None), now + 0.01)
                self.assertEqual(vive.socket.frames[-1][BUTTONS], 0)
                vive.close()
                self.assertEqual(vive.socket.frames[-1][BUTTONS], 0)
                self.assertEqual(vive.socket.frames[-1][2], 0)

    def test_touch_mouse_flips_axes_and_applies_mapping(self):
        class FakeMouse:
            def __init__(self):
                self.moves = []
                self.buttons = {}
            def width(self):
                return 1000
            def move(self, dx, dy):
                self.moves.append((dx, dy))
            def button(self, name, held):
                self.buttons[name] = held

        profile = replace(default_profile(Mode.TOUCH), flip_horizontal=True, flip_vertical=True, sensitivity=2,
                          bindings=("right", "middle", "back", "recenter", "scroll_up", "scroll_down"))
        with patch.object(outputs, "WinMouse", FakeMouse):
            mouse = outputs.MouseOutput(Mode.TOUCH, lambda _: None, profile)
        mouse.report(protocol.Report(0, None, (100, 100)), 1)
        mouse.report(protocol.Report(protocol.PAD, None, (105, 110)), 2)
        self.assertEqual(mouse.mouse.moves[-1], (-40, -80))
        self.assertTrue(mouse.mouse.buttons["middle"])
        mouse.report(protocol.Report(0, None, None), 3)
        self.assertFalse(mouse.mouse.buttons["middle"])

    def test_configuration_releases_old_mapping_without_clearing_bluetooth_report(self):
        class FakeVive:
            def __init__(self, status, profile, hand=protocol.HAND_RIGHT):
                self.profile = profile
                self.samples = []
                self.closed = False
            def report(self, report, now):
                self.samples.append(report.buttons)
            def close(self):
                self.closed = True

        router = outputs.OutputRouter(lambda _: None)
        with patch.object(outputs, "ViveOutput", FakeVive):
            router.report(protocol.Report(0, protocol.IDENTITY, None), 0)
            pressed = protocol.Report(protocol.PAD, protocol.IDENTITY, None)
            router.report(pressed, 1)
            previous = router.output.outputs[protocol.HAND_RIGHT]
            profiles = dict(router.profiles)
            profiles[Mode.VIVE] = replace(profiles[Mode.VIVE], sensitivity=1.5)
            router.configure(profiles)
            self.assertTrue(previous.closed)
            self.assertIs(router.last, pressed)
            router.report(pressed, 2)
            self.assertEqual(router.output.outputs[protocol.HAND_RIGHT].samples[-1], 0)
            router.report(protocol.Report(0, protocol.IDENTITY, None), 3)
            router.report(pressed, 4)
            self.assertEqual(router.output.outputs[protocol.HAND_RIGHT].samples[-1], protocol.PAD)


if __name__ == "__main__":
    unittest.main()
