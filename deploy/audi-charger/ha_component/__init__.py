"""Local-only SmartSolar interface to one registered Audi charging device."""
import asyncio
import errno
import json
import logging
import os
import socketserver
import stat
import threading
from pathlib import Path
import voluptuous as vol
from homeassistant.const import EVENT_HOMEASSISTANT_STOP
from homeassistant.exceptions import HomeAssistantError
from homeassistant.helpers import device_registry as dr
from .bridge import HA, Handler, KEY

DOMAIN = "smartsolar_audi_bridge"
CONFIG_SCHEMA = vol.Schema({vol.Optional(DOMAIN): vol.Any(None, {})}, extra=vol.ALLOW_EXTRA)
_LOGGER = logging.getLogger(__name__)
PRIVATE = Path("/run/audi-private")
SOCKET = Path("/run/smartsolar-audi/bridge.sock")


def start_server(hass):
    config = json.loads((PRIVATE / "config.json").read_text())
    key = (PRIVATE / "bridge-key").read_text().strip()
    if not KEY.fullmatch(key):
        raise ValueError("Invalid local bridge key.")
    loop = hass.loop

    async def link_status():
        device = dr.async_get(hass).async_get(config["haDeviceId"])
        if device is None or not hass.services.has_service("audiconnect", "execute_vehicle_action"):
            return False
        for entry_id in device.config_entries:
            entry = hass.config_entries.async_get_entry(entry_id)
            runtime = getattr(entry, "runtime_data", None)
            coordinator = getattr(runtime, "coordinator", None)
            if (getattr(entry, "domain", None) == "audiconnect" and coordinator
                    and coordinator.last_update_success and coordinator.data):
                return True
        return False

    def connection_status():
        return asyncio.run_coroutine_threadsafe(link_status(), loop).result(timeout=4)

    async def dispatch(path, body):
        if body is None and path.startswith("/api/states/"):
            entity = path.removeprefix("/api/states/")
            state = hass.states.get(entity)
            if state is None:
                raise ValueError("Audi charging sensor unavailable.")
            return {"state": state.state, "attributes": dict(state.attributes), "last_changed": state.last_changed.isoformat()}
        if (path == "/api/services/audiconnect/execute_vehicle_action" and body
                and body.get("device_id") == config["haDeviceId"]
                and body.get("action") in ("start_charger", "stop_charger")):
            await hass.services.async_call("audiconnect", "execute_vehicle_action", dict(body), blocking=True)
            return {}
        if (path == "/api/services/button/press" and body
                and config.get("refreshEntity") and body.get("entity_id") == config["refreshEntity"]):
            entity = hass.states.get(config["refreshEntity"])
            device = dr.async_get(hass).async_get(config["haDeviceId"])
            if entity is None or device is None:
                raise ValueError("Audi refresh button unavailable.")
            from homeassistant.helpers import entity_registry as er
            binding = er.async_get(hass).async_get(entity.entity_id)
            if binding is None or binding.device_id != device.id or binding.platform != "audiconnect":
                raise ValueError("Refresh button is not bound to Audi.")
            await hass.services.async_call("button", "press", {"entity_id": entity.entity_id}, blocking=True)
            return {}
        raise ValueError("Unsupported local action.")

    def request(path, body=None, timeout=4):
        future = asyncio.run_coroutine_threadsafe(dispatch(path, body), loop)
        # A caller timeout does not imply the car's command was cancelled.
        try:
            return future.result(timeout=timeout)
        except HomeAssistantError:
            raise OSError('Home Assistant did not confirm the action.') from None

    ha = HA(None, None, config["entities"], config["haDeviceId"], config["bridgeDeviceId"], transport=request, connection_status=connection_status, refresh_entity=config.get("refreshEntity"))
    if os.path.lexists(SOCKET):
        if not stat.S_ISSOCK(SOCKET.lstat().st_mode):
            raise ValueError("Unexpected local bridge socket path type.")
        import socket
        with socket.socket(socket.AF_UNIX) as probe:
            probe.settimeout(1)
            try:
                probe.connect(str(SOCKET))
            except OSError as error:
                if error.errno != errno.ECONNREFUSED:
                    raise
            else:
                raise ValueError("A local bridge is already listening.")
        SOCKET.unlink()

    class Server(socketserver.ThreadingUnixStreamServer):
        daemon_threads = True
        request_queue_size = 8

    server = Server(str(SOCKET), Handler, bind_and_activate=False)
    try:
        # Bind before listening, so unauthorised users cannot connect during a chmod race.
        server.server_bind()
        os.chmod(SOCKET, 0o660)
        server.ha, server.authorization = ha, ("Bearer " + key).encode()
        server.server_activate()
    except Exception:
        server.server_close()
        raise
    thread = threading.Thread(target=server.serve_forever, daemon=True, name="smartsolar-audi-bridge")
    thread.start()
    return server


async def async_setup(hass, config):
    try:
        server = await hass.async_add_executor_job(start_server, hass)
    except (OSError, ValueError, KeyError, TypeError):
        _LOGGER.error("SmartSolar Audi local bridge could not start; check private config and socket directory.")
        return False

    async def stop(_):
        def close():
            server.shutdown()
            server.server_close()
            try:
                SOCKET.unlink()
            except FileNotFoundError:
                pass
        await hass.async_add_executor_job(close)

    hass.bus.async_listen_once(EVENT_HOMEASSISTANT_STOP, stop)
    return True
