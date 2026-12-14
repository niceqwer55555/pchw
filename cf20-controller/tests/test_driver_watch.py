"""Offline tests. No real VR service, registry file, or controller is changed."""

import json
from pathlib import Path
from queue import SimpleQueue
import sys
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "src"))
from cf20 import driver_watch as watch, paths
from cf20.steamvr import RuntimeStatus


REAL_PUBLISH = paths._publish


class ViveRepairTests(unittest.TestCase):
    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.registry = self.root / "openvrpaths.vrpath"
        self.pref = self.root / "vive-repair.json"
        self.original = [str(self.root / "huaweicv1pro"), str(self.root / "nolo")]
        self.driver = str(paths.DRIVER)
        self.write(self.original + [self.driver])
        self.saved = []
        self.runtime = RuntimeStatus()
        self.mocked = []
        for ctx in (
            patch.object(paths, "OPENVR_PATHS", self.registry),
            patch.object(watch, "PREFERENCE", self.pref),
            patch.object(paths, "steamvr_bin", return_value=self.root),
            patch.object(paths, "_vrpathreg", side_effect=self.cli),
            patch.object(paths, "_publish", side_effect=self.publish),
            patch.object(paths, "launch_steamvr"),
            patch.object(watch, "runtime_status", side_effect=lambda: self.runtime),
        ):
            self.mocked.append(ctx.start())
            self.addCleanup(ctx.stop)
        self.launch = self.mocked[-2]
        self.real_publish = REAL_PUBLISH
        self.new_watch()

    def write(self, items):
        self.registry.write_text(json.dumps({
            "runtime": [str(self.root)], "config": [str(self.root)], "jsonid": "vrpathreg",
            "external_drivers": items,
        }), encoding="utf-8")

    def cli(self, binary, action, name):
        self.assertEqual((action, name), ("finddriver", "cf20vive"))
        return 1

    def publish(self, before, after):
        self.real_publish(before, after)
        self.saved.append("adddriver" if self.driver in after["external_drivers"] else "removedriver")

    def new_watch(self):
        self.agent = watch.DriverWatch(SimpleQueue())
        self.agent.step(10)

    def test_no_change_on_healthy_start(self):
        self.assertTrue(self.agent.previous.registered)
        self.assertTrue(self.agent.previous.automatic)
        self.assertFalse(self.saved)
        self.launch.assert_not_called()

    def test_config_rewritten_for_nolo_and_repaired_once(self):
        self.write(self.original)
        self.agent.step(11)
        self.assertFalse(self.saved)
        self.agent.step(11.18)
        self.agent.step(13)
        self.assertEqual(self.saved, ["adddriver"])
        self.assertEqual(paths.driver_entries(paths.vr_paths()), self.original + [self.driver])
        self.launch.assert_not_called()

    def test_partial_write_then_valid(self):
        self.registry.write_text('{"external_drivers":', encoding="utf-8")
        self.agent.step(11)
        self.agent.step(13)
        self.assertIsNone(self.agent.previous.registered)
        self.assertFalse(self.saved)
        self.write(self.original)
        self.agent.step(14)
        self.agent.step(14.2)
        self.assertEqual(self.saved, ["adddriver"])

    def test_fresh_install_is_opt_in(self):
        self.pref.unlink()
        self.write(self.original)
        self.new_watch()
        self.agent.step(15)
        self.assertFalse(self.agent.previous.automatic)
        self.assertFalse(self.saved)
        self.agent.step(16, "add")
        self.assertTrue(self.agent.previous.automatic)
        self.assertEqual(self.saved, ["adddriver"])

    def test_cold_start_with_previously_enabled_repair(self):
        self.write(self.original)
        self.new_watch()
        self.agent.step(10.2)
        self.assertEqual(self.saved, ["adddriver"])

    def test_remove_survives_restart(self):
        self.agent.step(11, "remove")
        self.new_watch()
        self.agent.step(25)
        self.assertFalse(self.agent.previous.registered)
        self.assertFalse(self.agent.previous.automatic)
        self.assertEqual(self.saved, ["removedriver"])
        self.assertEqual(paths.driver_entries(paths.vr_paths()), self.original)

    def test_stale_remove_never_becomes_add(self):
        self.write(self.original)
        self.agent.step(12, "remove")
        self.agent.step(15)
        self.assertFalse(self.saved)
        self.assertFalse(self.agent.previous.automatic)

    def test_disabled_checkbox_does_not_undo_user_choice(self):
        self.agent.step(11, "off")
        self.write(self.original)
        self.new_watch()
        self.agent.step(14)
        self.assertFalse(self.saved)
        self.agent.step(16, "on")
        self.agent.step(17)
        self.assertEqual(self.saved, ["adddriver"])

    def test_other_installation_is_not_replaced(self):
        self.write(self.original + [str(self.root / "other" / "cf20vive")])
        with self.assertRaisesRegex(RuntimeError, "另一目录"):
            paths.register_driver()
        self.assertFalse(self.saved)

    def test_finddriver_conflict_and_registration_race(self):
        self.write(self.original)
        with patch.object(paths, "_vrpathreg", return_value=0) as call:
            with self.assertRaisesRegex(RuntimeError, "同名"):
                paths.register_driver()
            self.assertEqual(call.call_count, 1)
        def rewritten(*args):
            self.write(self.original + [str(self.root / "another")])
            return 1
        with patch.object(paths, "_vrpathreg", side_effect=rewritten) as call:
            with self.assertRaisesRegex(RuntimeError, "更新"):
                paths.register_driver()
            self.assertEqual(call.call_count, 1)

    def test_manual_restart_once_waits_for_new_listener(self):
        self.runtime = RuntimeStatus(server=31)
        self.write(self.original)
        self.agent.step(11, "repair")
        self.agent.step(12, "repair")
        self.launch.assert_called_once_with(restart=True)
        self.assertTrue(self.agent.previous.busy)
        self.runtime = RuntimeStatus(server=31, listener=31)
        self.agent.step(16)
        self.assertTrue(self.agent.previous.busy)
        self.runtime = RuntimeStatus(server=33, listener=33)
        self.agent.step(20)
        self.assertTrue(self.agent.previous.live.online)
        self.assertFalse(self.agent.previous.busy)

    def test_start_only_if_requested_no_restart_loop(self):
        self.agent.step(11, "repair")
        self.agent.step(56)
        self.agent.step(100)
        self.launch.assert_called_once_with(restart=False)
        self.assertFalse(self.agent.previous.busy)

    def test_port_conflict(self):
        self.runtime = RuntimeStatus(server=61, listener=44)
        self.agent.step(11, "repair")
        self.assertFalse(self.agent.previous.live.online)
        self.assertIn("占用", self.agent.previous.text)
        self.launch.assert_not_called()

    def test_safe_mode_does_not_force_enable(self):
        self.write(self.original)
        (self.root / "steamvr.vrsettings").write_text(
            '{"driver_cf20vive":{"blocked_by_safe_mode":true}}', encoding="utf-8")
        self.agent.step(12, "repair")
        self.assertTrue(self.agent.previous.blocked)
        self.launch.assert_not_called()
        self.assertFalse(self.saved)

    def test_repeated_overwrite_is_throttled(self):
        for i in range(5):
            self.write(self.original)
            self.agent.step(12 + i)
            self.agent.step(12.25 + i)
        self.assertEqual(len(self.saved), 3)
        self.agent.step(31)
        self.assertEqual(len(self.saved), 4)
        self.launch.assert_not_called()


if __name__ == "__main__":
    unittest.main()
