"""Private, one-car Home Assistant relay. Serves HTTP only over a Unix socket."""
import datetime as dt
import hmac
import ipaddress
import json
import os
import re
import socketserver
import stat
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid
from http.server import BaseHTTPRequestHandler
from pathlib import Path

UTC = dt.timezone.utc
FIELDS = ("power", "charging", "plug", "updated", "battery", "target")
ENTITY = re.compile(r"(?:sensor|number|binary_sensor)\.[a-z0-9_]{1,103}\Z")
KEY = re.compile(r"[A-Za-z0-9_-]{43,128}\Z")
MAX_BODY = 32768
RFC1918 = [ipaddress.ip_network(v) for v in ("10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16")]


def timestamp(value):
    try:
        parsed = dt.datetime.fromisoformat(value[:-1] + "+00:00" if isinstance(value, str) and value.endswith("Z") else value)
        return parsed.astimezone(UTC) if parsed.tzinfo else None
    except (TypeError, ValueError):
        return None


def canonical_uuid(value):
    try:
        parsed = uuid.UUID(value)
        return str(parsed) if parsed.int else None
    except (AttributeError, ValueError, TypeError):
        return None


def home_assistant_origin(raw):
    uri = urllib.parse.urlsplit(raw)
    try:
        ip = ipaddress.IPv4Address(uri.hostname)
    except (TypeError, ValueError):
        raise ValueError("HA origin must use a pinned local IPv4 address.") from None
    if (uri.scheme != "http" or uri.port != 8123 or uri.username is not None
            or uri.password is not None or uri.path not in ("", "/") or uri.query or uri.fragment
            or not any(ip in prefix for prefix in RFC1918)):
        raise ValueError("HA origin must be a pinned RFC1918 address on port 8123.")
    return f"http://{ip}:8123"


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


class HA:
    def __init__(self, base, token, entities, device, bridge_id, transport=None, connection_status=None, refresh_entity=None):
        self.base = home_assistant_origin(base) if transport is None else None
        self.token = token
        if transport is None and (not token or len(token) > 1024 or any(c.isspace() for c in token)):
            raise ValueError("Invalid Home Assistant credential.")
        self.entities = {key: entities[key] for key in FIELDS}
        if not all(ENTITY.fullmatch(v) for v in self.entities.values()):
            raise ValueError("Invalid sensor entity identifier.")
        if not re.fullmatch(r"[a-f0-9]{32}", device) or canonical_uuid(bridge_id) != bridge_id:
            raise ValueError("Invalid pinned vehicle or bridge identity.")
        self.device, self.bridge_id = device, bridge_id
        self.transport = transport
        self.connection_status = connection_status
        if refresh_entity is not None and not re.fullmatch(r"button\.[a-z0-9_]{1,103}", refresh_entity):
            raise ValueError("Invalid pinned refresh button.")
        self.refresh_entity = refresh_entity
        self.last_refresh_at = None
        self.opener = urllib.request.build_opener(urllib.request.ProxyHandler({}), NoRedirect()) if transport is None else None
        self.gate = threading.Lock()
        self.cache_gate = threading.Lock()
        self.cached = None
        self.seen = {}

    def request(self, path, body=None, timeout=4):
        if self.transport is not None:
            return self.transport(path, body, timeout)
        headers = {"Authorization": f"Bearer {self.token}", "Accept": "application/json"}
        data = None
        if body is not None:
            data = json.dumps(body).encode()
            headers["Content-Type"] = "application/json"
        with self.opener.open(urllib.request.Request(self.base + path, data=data, headers=headers), timeout=timeout) as response:
            result = response.read(MAX_BODY + 1)
            if len(result) > MAX_BODY:
                raise ValueError("HA response too large.")
            return json.loads(result)

    def read(self, cache=True):
        with self.cache_gate:
            before = time.monotonic()
            if cache and self.cached and before - self.cached[0] < 3:
                return self.cached[1]
            status = {key: self.request("/api/states/" + self.entities[key]) for key in FIELDS}
            value = {key: entry.get("state") for key, entry in status.items()}
            stamp = timestamp(value["updated"])
            can_charge = {"charging": True, "readyForCharging": False, "notReadyForCharging": False,
                          "chargeComplete": False, "chargingComplete": False}.get(value["charging"])
            plugged = {"pluggedIn": True, "plugged": True, "plugged in": True, "plugged_in": True, "on": True,
                       "off": False, "unplugged": False, "unpluggedIn": False}.get(str(value["plug"]))
            if plugged is None:
                plugged = {"connected": True, "disconnected": False}.get(str(value["plug"]).lower())
            unit = status["power"].get("attributes", {}).get("unit_of_measurement")
            watts = numeric(value["power"], 1000 if unit == "kW" else 1, 100000) if unit in ("W", "kW") else None
            online = self.connection_status() if self.connection_status is not None else all(value[k] not in ("unavailable", "unknown", None) for k in ("power", "charging", "plug"))
            view = {"deviceId": self.bridge_id, "online": online, "pluggedIn": plugged, "charging": can_charge, "powerWatts": watts,
                    "batteryPercent": numeric(value["battery"], 1, 100), "targetPercent": numeric(value["target"], 1, 100),
                    "observedAt": stamp.isoformat() if stamp else None,
                    "errorCode": "audi_charging_error" if value["charging"] == "error" else None}
            change = timestamp(status["power"].get("last_changed"))
            result = (view, stamp, change)
            self.cached = (time.monotonic(), result)
            return result

    def refresh(self):
        if not self.refresh_entity:
            raise ValueError("The Audi refresh button is not configured.")
        if not self.gate.acquire(blocking=False):
            return self.read()[0]
        try:
            now = time.monotonic()
            if self.last_refresh_at is None or now - self.last_refresh_at >= 60:
                self.last_refresh_at = now
                self.request("/api/services/button/press", {"entity_id": self.refresh_entity}, timeout=34)
            return self.read(cache=False)[0]
        finally:
            self.gate.release()

    def change(self, command, desired):
        if not self.gate.acquire(blocking=False):
            return {"status": "rejected"}
        try:
            now = dt.datetime.now(UTC)
            self.seen = {key: value for key, value in self.seen.items() if now - value < dt.timedelta(hours=1)}
            if command in self.seen:
                return {"status": "uncertain"}
            before, stamp, changed = self.read(cache=False)
            if before.get("online") is False or not stamp or not 0 <= (now - stamp).total_seconds() <= 480 or before["pluggedIn"] is not True:
                return {"status": "rejected"}
            power = before["powerWatts"]
            if power is None or before["charging"] is None or (power > 0) != before["charging"]:
                return {"status": "rejected"}
            if before["charging"] == desired:
                return {"status": "confirmed", "state": before}
            if desired and (before["batteryPercent"] is None or before["targetPercent"] is None
                            or before["batteryPercent"] >= before["targetPercent"]):
                return {"status": "rejected"}
            if len(self.seen) >= 300:
                return {"status": "rejected"}
            self.seen[command] = now
            sent = dt.datetime.now(UTC)
            deadline = time.monotonic() + 66
            try:
                self.request("/api/services/audiconnect/execute_vehicle_action",
                             {"device_id": self.device, "action": "start_charger" if desired else "stop_charger"},
                             timeout=32)
            except urllib.error.HTTPError as error:
                if error.code in (401, 403, 404):
                    return {"status": "rejected"}
            except (OSError, ValueError):
                pass  # Some transport failures occur after dispatch. Never replay.
            while time.monotonic() < deadline:
                try:
                    current, updated, power_changed = self.read(cache=False)
                    power = current["powerWatts"]
                    if (current.get("online") is not False and current["pluggedIn"] is True and current["charging"] == desired
                            and power is not None and (power > 0) == desired
                            and updated and updated > stamp and updated >= sent - dt.timedelta(seconds=3)
                            and power_changed and (changed is None or power_changed > changed)
                            and power_changed >= sent - dt.timedelta(seconds=1)):
                        return {"status": "confirmed", "state": current}
                except (OSError, ValueError, KeyError, TypeError):
                    pass
                time.sleep(2)
            return {"status": "uncertain"}
        finally:
            self.gate.release()


def numeric(raw, multiplier, maximum):
    try:
        value = float(raw) * multiplier
        return round(value) if 0 <= value <= maximum else None
    except (ValueError, TypeError, OverflowError):
        return None


class Handler(BaseHTTPRequestHandler):
    def setup(self):
        self.request.settimeout(8)
        super().setup()

    def log_message(self, *_):
        pass

    def respond(self, status, value):
        body = json.dumps(value, separators=(",", ":")).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Connection", "close")
        self.end_headers()
        self.wfile.write(body)

    def authorized(self):
        headers = self.headers.get_all("Authorization") or []
        if len(headers) != 1 or not hmac.compare_digest(headers[0].encode(), self.server.authorization):
            self.respond(401, {"error": "authorization_required"})
            return False
        return True

    def do_GET(self):
        if not self.authorized():
            return
        if self.path != "/state":
            self.respond(404, {"error": "not_found"})
            return
        try:
            self.respond(200, self.server.ha.read()[0])
        except (OSError, ValueError, KeyError, TypeError):
            self.respond(503, {"error": "telemetry_unavailable"})

    def read_body(self):
        lengths = self.headers.get_all("Content-Length") or []
        encodings = self.headers.get_all("Transfer-Encoding") or []
        if not encodings:
            if len(lengths) != 1 or not re.fullmatch(r"[0-9]{1,4}", lengths[0]):
                raise ValueError("Invalid request length.")
            length = int(lengths[0])
            if not 1 <= length <= 1024:
                raise ValueError("Invalid request length.")
            body = self.rfile.read(length)
            if len(body) != length:
                raise ValueError("Incomplete request body.")
            return body
        if lengths or len(encodings) != 1 or encodings[0].lower() != "chunked":
            raise ValueError("Invalid request framing.")
        body = bytearray()
        for _ in range(32):
            line = self.rfile.readline(16)
            if not re.fullmatch(rb"[0-9A-Fa-f]{1,4}\r\n", line):
                raise ValueError("Invalid chunk length.")
            length = int(line[:-2], 16)
            if not length:
                if not body or self.rfile.read(2) != b"\r\n":
                    raise ValueError("Invalid final chunk.")
                return bytes(body)
            if len(body) + length > 1024:
                raise ValueError("Request body too large.")
            chunk = self.rfile.read(length)
            if len(chunk) != length or self.rfile.read(2) != b"\r\n":
                raise ValueError("Invalid chunk framing.")
            body.extend(chunk)
        raise ValueError("Too many chunks.")

    def do_POST(self):
        if not self.authorized():
            return
        if self.path not in ("/start", "/stop", "/refresh"):
            self.respond(404, {"error": "not_found"})
            return
        try:
            body = json.loads(self.read_body())
            if body["deviceId"] != self.server.ha.bridge_id:
                raise ValueError
            if self.path != "/refresh":
                command = body["commandId"]
                if canonical_uuid(command) != command:
                    raise ValueError
        except (ValueError, KeyError, TypeError):
            self.respond(400, {"error": "invalid_command"})
            return
        if self.path == "/refresh":
            try:
                self.respond(200, self.server.ha.refresh())
            except (OSError, ValueError, KeyError, TypeError):
                self.respond(503, {"error": "telemetry_refresh_unavailable"})
            return
        try:
            result = self.server.ha.change(command, self.path == "/start")
        except (OSError, ValueError, KeyError, TypeError):
            result = {"status": "uncertain"}
        self.respond(200, result)


def main():
    if not hasattr(socketserver, "ThreadingUnixStreamServer"):
        raise RuntimeError("The bridge requires Unix-domain socket support.")

    class Server(socketserver.ThreadingUnixStreamServer):
        daemon_threads = True
        request_queue_size = 8

    key = Path(os.environ["AUDI_BRIDGE_KEY_FILE"]).read_text().strip()
    if not KEY.fullmatch(key):
        raise ValueError("Invalid bridge key.")
    cfg = json.loads(Path(os.environ["AUDI_BRIDGE_CONFIG"]).read_text())
    token = Path(os.environ["AUDI_HA_TOKEN_FILE"]).read_text().strip()
    ha = HA(cfg["haOrigin"], token, cfg["entities"], cfg["haDeviceId"], cfg["bridgeDeviceId"], refresh_entity=cfg.get("refreshEntity"))
    path = Path("/run/smartsolar-audi/bridge.sock")
    try:
        if path.exists() and stat.S_ISSOCK(path.lstat().st_mode):
            path.unlink()
    except FileNotFoundError:
        pass
    os.umask(0o117)
    with Server(str(path), Handler) as server:
        server.ha, server.authorization = ha, ("Bearer " + key).encode()
        server.serve_forever()


if __name__ == "__main__":
    main()
