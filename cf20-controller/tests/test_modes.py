import ctypes
import math
from pathlib import Path
import struct
import sys
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "src"))

from cf20 import outputs, protocol


class ProtocolTests(unittest.TestCase):
    def test_pose_buttons_and_touch(self):
        data = bytearray(20)
        data[0] = 0xC0 | protocol.TRIGGER | protocol.HOME
        struct.pack_into(">4h", data, 1, 32767, 0, 0, 0)
        data[15], data[16] = 130, 42
        result = protocol.decode(data)
        self.assertEqual(result.buttons, protocol.TRIGGER | protocol.HOME)
        self.assertEqual(result.attitude, protocol.IDENTITY)
        self.assertEqual(result.touch, (130, 42))
        self.assertIsNone(protocol.decode(data[:-1]))
        data[0] &= 63
        self.assertIsNone(protocol.decode(data))

    def test_touch_neutral_and_no_attitude(self):
        data = bytearray(20)
        data[0] = 0xC0
        sample = protocol.decode(data)
        self.assertIsNone(sample.touch)
        self.assertIsNone(sample.attitude)
        self.assertEqual(protocol.touch_axes(None), (0, 0))

    def test_rotation_direction(self):
        angle = math.radians(30)
        yaw = (math.cos(angle / 2), 0., 0., math.sin(angle / 2))
        pitch = (math.cos(angle / 2), 0., math.sin(angle / 2), 0.)
        roll = (math.cos(angle / 2), math.sin(angle / 2), 0., 0.)
        self.assertAlmostEqual(protocol.pointing_angles(yaw)[0], angle)
        self.assertAlmostEqual(protocol.pointing_angles(pitch)[1], angle)
        self.assertEqual(protocol.pointing_angles(roll), (0, 0))
        self.assertAlmostEqual(protocol.steam_axes(yaw)[2], -math.sin(angle / 2))
        self.assertAlmostEqual(protocol.relative(yaw, yaw)[0], 1.0)
        self.assertEqual(protocol.FRAME.size, 48)
        self.assertEqual(ctypes.sizeof(outputs.XboxReport), 12)


class FakeOutput:
    def __init__(self, *args):
        self.reports = []
        self.closed = False

    def report(self, report, now):
        self.reports.append(report)

    def close(self):
        self.closed = True


class ModeTransitions(unittest.TestCase):
    def setup_router(self):
        replacements = patch.multiple(
            outputs, ViveOutput=FakeOutput, ViveRouter=FakeOutput,
            XboxOutput=FakeOutput, MouseOutput=FakeOutput,
        )
        self.addCleanup(replacements.stop)
        replacements.start()
        return outputs.OutputRouter(lambda message: None)

    def test_switches_release_and_do_not_carry_held_input(self):
        router = self.setup_router()
        router.report(protocol.Report(0, protocol.IDENTITY, None), 1)
        previous = router.output
        held = protocol.Report(protocol.TRIGGER, protocol.IDENTITY, (140, 150))
        router.report(held, 2)
        for mode in [outputs.Mode.XBOX, outputs.Mode.AIR, outputs.Mode.TOUCH, outputs.Mode.VIVE]:
            router.switch(mode)
            self.assertTrue(previous.closed)
            self.assertIsNot(previous, router.output)
            router.report(held, 3)
            self.assertEqual(router.output.reports[-1].buttons, 0)
            self.assertIsNone(router.output.reports[-1].touch)
            previous = router.output
        router.report(protocol.Report(0, protocol.IDENTITY, None), 4)
        router.report(held, 5)
        self.assertEqual(router.output.reports[-1].buttons, protocol.TRIGGER)
        self.assertEqual(router.output.reports[-1].touch, (140, 150))
        previous = router.output
        router.reset()
        self.assertTrue(previous.closed)
        self.assertIsNone(router.output)

    def test_pause_has_no_output_and_first_held_button_is_filtered(self):
        router = self.setup_router()
        held = protocol.Report(protocol.HOME, protocol.IDENTITY, None)
        router.report(held, 1)
        self.assertEqual(router.output.reports[-1].buttons, 0)
        previous = router.output
        router.set_paused(True)
        self.assertTrue(previous.closed)
        router.report(held, 2)
        self.assertIsNone(router.output)
        router.set_paused(False)
        router.report(held, 3)
        self.assertEqual(router.output.reports[-1].buttons, 0)

    def test_xbox_mapping(self):
        received = []
        class FakeXbox:
            def update(self, report):
                received.append(report)
            def close(self):
                pass

        with patch.object(outputs, "XboxDevice", FakeXbox):
            device = outputs.XboxOutput(lambda _: None)
        device.report(protocol.Report(protocol.HOME | protocol.TRIGGER | protocol.BACK,
                                      protocol.IDENTITY, (254, 32)), 1)
        last = received[-1]
        self.assertEqual(last.buttons, 0x2020)
        self.assertEqual(last.rt, 255)
        self.assertEqual(last.rx, 32767)
        self.assertEqual(last.ry, 32767)
        device.report(protocol.Report(0, protocol.IDENTITY, None), 2)
        self.assertEqual(received[-1].buttons, 0)
        self.assertEqual(received[-1].rt, 0)
        self.assertEqual(received[-1].rx, 0)


if __name__ == "__main__":
    unittest.main()
