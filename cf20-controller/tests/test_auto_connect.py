"""Bluetooth lifecycle tests with fake advertisements and a temporary history."""
import asyncio
from pathlib import Path
from queue import SimpleQueue
import sys
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest
from unittest.mock import AsyncMock, Mock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "src"))
from cf20 import ble

A = "AA:00:11:22:33:44"
B = "BB:00:11:22:33:44"


class AutoConnectTests(unittest.IsolatedAsyncioTestCase):
    def setUp(self):
        tmp = TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        p = patch.object(ble, "HISTORY", Path(tmp.name) / "controllers.json")
        p.start()
        self.addCleanup(p.stop)
        self.worker = ble.BluetoothWorker(SimpleQueue())
        self.worker.router = Mock()
        self.device = SimpleNamespace(address=A, name=None)

    async def test_only_valid_data_saved_and_reloaded(self):
        w = self.worker
        w.check_auto(0)
        self.assertIsNone(w.search)
        w.token = object()
        w.listening = True
        w.pending_address = A
        w.packet(w.token, bytes(20))
        self.assertFalse(ble.HISTORY.exists())
        w.packet(w.token, bytes([192]) + bytes(19))
        self.assertEqual(ble.read_history(), (True, [A]))
        w.dispatch("auto", False)
        self.assertEqual(ble.read_history(), (False, [A]))
        self.assertFalse(ble.BluetoothWorker(SimpleQueue()).auto)

    async def test_remembered_only_and_disconnect_retry(self):
        w = self.worker
        w.known = [B, A]
        async def advertise(match, timeout):
            self.assertFalse(match(SimpleNamespace(address="CC:00:11:22:33:44"), None))
            self.assertTrue(match(SimpleNamespace(address=A.lower()), None))
            return self.device

        client = Mock()
        client.connect = AsyncMock()
        client.disconnect = AsyncMock()
        async def subscribe(char, callback):
            callback(None, bytes([192]) + bytes(19))
            lost(client)
        client.start_notify = subscribe
        def create(device, disconnected_callback, **kwargs):
            nonlocal lost
            lost = disconnected_callback
            self.assertEqual(device, self.device)
            return client
        lost = None
        with patch.object(ble.BleakScanner, "find_device_by_filter", advertise), patch.object(ble, "BleakClient", create):
            w.check_auto(1)
            await w.search
            w.check_auto(2)
            await asyncio.wait_for(w.job, 1)
            client.disconnect.assert_awaited_once()
            w.router.report.assert_called_once()
            w.check_auto(w.retry_at - 0.1)
            self.assertIsNone(w.search)
            w.check_auto(w.retry_at + 1)
            self.assertIsNotNone(w.search)
            await w.stop_search()

    async def test_manual_disconnect_and_rearm(self):
        w = self.worker
        w.known = [A]
        w.dispatch("disconnect", None)
        w.check_auto(10)
        self.assertIsNone(w.search)
        w.dispatch("auto", True)
        with patch.object(ble.BleakScanner, "find_device_by_filter", AsyncMock(return_value=None)):
            w.check_auto(11)
            await w.search
            w.check_auto(12)
            self.assertIsNone(w.job)
            w.check_auto(13)
            self.assertIsNotNone(w.search)
            await w.stop_search()

    async def test_manual_scan_cancels_wait(self):
        w = self.worker
        w.known = [A]
        started = asyncio.Event()
        async def wait(*args, **kwargs):
            started.set()
            await asyncio.Event().wait()
        with patch.object(ble.BleakScanner, "find_device_by_filter", wait), patch.object(
                ble.BleakScanner, "discover", AsyncMock(return_value={})) as scan:
            loop = asyncio.create_task(w.loop())
            await asyncio.wait_for(started.wait(), 1)
            w.send("scan")
            await asyncio.sleep(0.15)
            w.send("close")
            await asyncio.wait_for(loop, 1)
            scan.assert_awaited_once()
            self.assertIsNone(w.search)

    async def test_bluetooth_off_backoff(self):
        w = self.worker
        w.known = [A]
        with patch.object(ble.BleakScanner, "find_device_by_filter", AsyncMock(side_effect=OSError)):
            w.check_auto(0)
            await asyncio.sleep(0)
            w.check_auto(1)
            self.assertEqual(w.retry_at, 6)
            w.check_auto(2)
            self.assertIsNone(w.search)

    async def test_invalid_history(self):
        ble.HISTORY.write_text("broken")
        self.assertEqual(ble.read_history(), (True, []))


if __name__ == "__main__":
    unittest.main()
