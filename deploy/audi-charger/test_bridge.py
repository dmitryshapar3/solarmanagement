import os
import socket
import socketserver
import tempfile
import threading
import datetime as dt
import json
import unittest
from unittest.mock import patch

from bridge import HA, Handler, UTC, home_assistant_origin, numeric

ID = "9feb708e-7fd0-43a2-976c-4a63be48f9c0"
CMD = "4e2eb7e0-8d8a-40c0-8486-c2ad5bbbc167"


class TestBridge(unittest.TestCase):
    def make_bridge(self):
        names = {key: ("binary_sensor" if key == "plug" else "sensor") + "." + key
                 for key in ("power", "charging", "plug", "updated", "battery", "target")}
        return HA("http://192.168.10.2:8123", "ng123", names, "a" * 32, ID)

    def test_pins_private_origin(self):
        self.assertEqual(home_assistant_origin("http://192.168.12.2:8123/"), "http://192.168.12.2:8123")
        for value in ("http://192.168.1.1:8123/api/", "http://127.0.0.1:8123", "http://8.8.8.8:8123",
                      "http://x@192.168.10.1:8123", "http://192.168.10.1:8123/?x=1", "http://ha.local:8123"):
            with self.subTest(value=value), self.assertRaises(ValueError):
                home_assistant_origin(value)

    def test_audi_power_and_home_assistant_binary_plug(self):
        relay = self.make_bridge()
        d = {"power": "2.3", "charging": "charging", "plug": "on", "updated": "2026-12-04T08:30:00Z",
             "battery": "72", "target": "80"}
        relay.request = lambda path: {"state": d[path.rsplit(".", 1)[1]], "attributes": {"unit_of_measurement": "kW"}}
        state, stamp, _ = relay.read()
        self.assertEqual(state["powerWatts"], 2300)
        self.assertTrue(state["pluggedIn"])
        self.assertTrue(state["charging"])
        self.assertIsNotNone(stamp)
        self.assertIsNone(numeric("nan", 1000, 100000))

    def test_confirms_stop_and_does_not_replay(self):
        relay = self.make_bridge()
        fixed = dt.datetime.now(UTC)
        old = fixed - dt.timedelta(seconds=10)
        before = {"pluggedIn": True, "charging": True, "powerWatts": 2300, "batteryPercent": 72, "targetPercent": 80}
        after = dict(before, charging=False, powerWatts=0)
        states = iter(((before, old, old), (after, fixed + dt.timedelta(seconds=1), fixed + dt.timedelta(seconds=1))))
        relay.read = lambda **kwargs: next(states)
        with patch.object(relay, "request", return_value={}) as request:
            self.assertEqual(relay.change(CMD, False)["status"], "confirmed")
            self.assertEqual(relay.change(CMD, False)["status"], "uncertain")
            request.assert_called_once_with("/api/services/audiconnect/execute_vehicle_action",
                {"device_id": "a" * 32, "action":"stop_charger"}, timeout=32)

    def test_at_target_and_stale_observation_send_nothing(self):
        relay = self.make_bridge()
        now = dt.datetime.now(UTC)
        off = {"pluggedIn": True, "charging": False, "powerWatts": 0, "batteryPercent": 80, "targetPercent": 80}
        with patch.object(relay, "request") as request:
            relay.read = lambda **kw: (off, now, now)
            self.assertEqual(relay.change(CMD, True)["status"], "rejected")
            old = now - dt.timedelta(minutes=12)
            relay.read = lambda **kw: (dict(off, batteryPercent=70), old, old)
            self.assertEqual(relay.change(CMD, True)["status"], "rejected")
            request.assert_not_called()

    def test_explicit_refresh_has_a_cooldown_and_never_switches_charging(self):
        relay = self.make_bridge()
        relay.refresh_entity = "button.q5_refresh_vehicle_data"
        with patch.object(relay, "request", return_value={}) as request:
            relay.read = lambda **kwargs: ({"charging": False}, None, None)
            self.assertFalse(relay.refresh()["charging"])
            self.assertFalse(relay.refresh()["charging"])
            request.assert_called_once_with("/api/services/button/press", {"entity_id": "button.q5_refresh_vehicle_data"}, timeout=34)

    def test_ack_without_physical_change_is_never_success(self):
        relay = self.make_bridge()
        old = dt.datetime.now(UTC) - dt.timedelta(seconds=10)
        before = {"pluggedIn": True, "charging": True, "powerWatts": 2300, "batteryPercent": 72, "targetPercent": 80}
        relay.read = lambda **kw: (before, old, old)
        with patch.object(relay, "request", return_value={}) as request, \
                patch("bridge.time.monotonic", side_effect=[0, 1, 67]), patch("bridge.time.sleep"):
            self.assertEqual(relay.change(CMD, False)["status"], "uncertain")
            request.assert_called_once()


    @unittest.skipUnless(hasattr(socketserver, "ThreadingUnixStreamServer"), "Unix socket integration on Linux")
    def test_wire_route_requires_key_and_cannot_retarget_vehicle(self):
        relay = self.make_bridge()
        mock_state = {"deviceId": ID, "charging": False, "pluggedIn": True, "powerWatts": 0}
        relay.read = lambda: (mock_state, None, None)
        with tempfile.TemporaryDirectory() as tmp:
            filename = os.path.join(tmp, "test.sock")
            with socketserver.ThreadingUnixStreamServer(filename, Handler) as server:
                server.ha, server.authorization = relay, b"Bearer test-key"
                thread = threading.Thread(target=server.serve_forever, daemon=True)
                thread.start()
                try:
                    def send(method, path, key, data=None, chunked=False):
                        with socket.socket(socket.AF_UNIX) as sock:
                            sock.connect(filename)
                            encoded = json.dumps(data).encode() if data is not None else b""
                            if chunked:
                                framing = "Transfer-Encoding: chunked"
                                parts = [encoded[:9], encoded[9:]]
                                encoded = b"".join(f"{len(part):x}\r\n".encode() + part + b"\r\n" for part in parts) + b"0\r\n\r\n"
                            else:
                                framing = f"Content-Length: {len(encoded)}"
                            wire = (f"{method} {path} HTTP/1.1\r\nHost: localhost\r\nAuthorization: Bearer {key}\r\n"
                                    f"{framing}\r\nConnection: close\r\n\r\n").encode()
                            sock.sendall(wire + encoded)
                            with sock.makefile("rb") as stream:
                                raw = stream.read()
                            return int(raw.split(b" ", 2)[1])
                    with patch.object(relay, "refresh", return_value=mock_state) as refresh:
                        self.assertEqual(send("POST", "/refresh", "wrong", {"deviceId": ID}, True), 401)
                        self.assertEqual(send("POST", "/refresh", "test-key", {"deviceId": CMD}, True), 400)
                        self.assertEqual(send("POST", "/refresh", "test-key", {"deviceId": ID}, True), 200)
                        refresh.assert_called_once_with()
                    self.assertEqual(send("GET", "/state", "wrong"), 401)
                    self.assertEqual(send("GET", "/state", "test-key"), 200)
                    self.assertEqual(send("GET", "/api/states", "test-key"), 404)
                    with patch.object(relay, "change", return_value={"status": "confirmed"}) as change:
                        self.assertEqual(send("POST", "/stop", "test-key", {"commandId": CMD, "deviceId": CMD}), 400)
                        self.assertEqual(send("POST", "/stop", "test-key", {"commandId": CMD, "deviceId": ID}), 200)
                        change.assert_called_once_with(CMD, False)
                finally:
                    server.shutdown()
                    thread.join(timeout=2)


if __name__ == "__main__":
    unittest.main()
