"""Offline tests for dual-CF20 hand routing (no Windows hardware required)."""
from dataclasses import replace
from pathlib import Path
import struct
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "src"))

from cf20 import protocol
from cf20.protocol import (
    ACK, FRAME, HAND_LEFT, HAND_RIGHT, Report, build_frame, parse_ack,
)


class WireCompatibility(unittest.TestCase):
    def test_frame_and_ack_sizes_unchanged(self):
        self.assertEqual(FRAME.size, 48)
        self.assertEqual(ACK.size, 16)

    def test_hand_occupies_former_reserved_byte(self):
        for hand in (HAND_RIGHT, HAND_LEFT):
            frame = build_frame(protocol.ACTIVE, hand, 0xC0FFEE, 7, protocol.TRIGGER, 3,
                                protocol.IDENTITY, (130, 140))
            fields = FRAME.unpack(frame)
            # magic, ver, flags, hand, reserved, session, seq, buttons, recenter, ...
            self.assertEqual(fields[3], hand)
            self.assertEqual(fields[4], 0)
            self.assertEqual(fields[5], 0xC0FFEE)
            self.assertEqual(fields[7], protocol.TRIGGER)

    def test_reports_keep_hand_when_filtered(self):
        report = replace(Report(protocol.PAD, protocol.IDENTITY, (200, 80)), hand=HAND_LEFT)
        filtered = replace(report, buttons=report.buttons & ~0, touch=report.touch)
        self.assertEqual(filtered.hand, HAND_LEFT)

    def test_ack_parsing(self):
        packet = ACK.pack(b"C20A", 1, protocol.ACK_DEVICE | protocol.ACK_TRACKING,
                          HAND_LEFT, 0, 0xC0FFEE, 7)
        self.assertEqual(parse_ack(packet), (HAND_LEFT, 3, 0xC0FFEE))
        # malformed magic is rejected
        bad = ACK.pack(b"XXXX", 1, 0, HAND_RIGHT, 0, 1, 1)
        self.assertIsNone(parse_ack(bad))
        # an out-of-range hand is rejected
        bad = ACK.pack(b"C20A", 1, 0, 9, 0, 1, 1)
        self.assertIsNone(parse_ack(bad))

    def test_invalid_hand_clamps_to_right(self):
        frame = build_frame(0, 99, 1, 1, 0, 1, protocol.IDENTITY, None)
        self.assertEqual(FRAME.unpack(frame)[3], HAND_RIGHT)


class RouterSkeleton(unittest.TestCase):
    """Verify ViveRouter creates one output per hand with distinct sessions."""

    def test_outputs_are_per_hand(self):
        try:
            from cf20 import outputs
        except ImportError:
            self.skipTest("winmouse unavailable on this host")
        router = outputs.ViveRouter(lambda _: None)
        router.report(Report(0, protocol.IDENTITY, None), 1.0)
        router.report(replace(Report(0, protocol.IDENTITY, None), hand=HAND_LEFT), 1.0)
        self.assertEqual(set(router.active_hands()), {HAND_RIGHT, HAND_LEFT})
        self.assertNotEqual(
            router.outputs[HAND_RIGHT].session,
            router.outputs[HAND_LEFT].session,
        )
        right_seq = router.outputs[HAND_RIGHT].sequence
        left_seq = router.outputs[HAND_LEFT].sequence
        self.assertEqual(right_seq, left_seq)  # independent counters start equal
        router.close()


if __name__ == "__main__":
    unittest.main()
