# Audi Charger (Home Assistant)

Audi Charger is a socket provider for **one** operator-pinned vehicle. The normal SmartSolar device and rule surfaces use charging Start/Stop in place of switching mains. It never writes charge targets, starts the engine, unlocks the car, or controls the wallbox. No existing devices or rules are changed or copied.

## Deployment

- Use the signed Audi Charger provider package from the standard integration bundle. No new public integration origins are needed.
- Deploy `deploy/audi-charger/bridge.py` with Python 3.10+ as a dedicated service/container. Do not publish a TCP port. Share a host-managed socket directory mounted at `/run/smartsolar-audi` in the relay and read-only in SmartSolar. Grant the bridge service and SmartSolar app group access; use directory mode 2770 and socket mode 0660. SmartSolar never receives the relay's Home Assistant token. The optional docker-compose.audi-charger.yml overlay provides those mounts without publishing a port.
- The relay must run on the trusted home server/network, with egress restricted to the pinned Home Assistant endpoint. It uses a literal private IPv4 address on port 8123. Do not cross an untrusted network with this HTTP endpoint. Do not proxy or publish Home Assistant to the internet.
- Provision a dedicated lowest-privilege Home Assistant user permitted to read the six entities and call `audiconnect.execute_vehicle_action` on this installation. Store its token in a relay-only file and set `AUDI_HA_TOKEN_FILE` to that path. Never expose the credential in reports or source. Prefer a dedicated Home Assistant installation with no unrelated devices.
- Generate an independent random local bridge key (e.g. `secrets.token_urlsafe(32)`), stored in a relay-only file referenced by `AUDI_BRIDGE_KEY_FILE`. Enter it only in the Audi Charger connector secret field in SmartSolar. Do not reuse the HA token. Set `AUDI_BRIDGE_CONFIG` to the operator-managed JSON file, using `example.config.json` as a template. For the supplied Compose overlay, put the operator files in the private directory under the names config.json, bridge-key and ha-token, with access limited to UID/GID 1654. Confirm each actual entity ID, and generate a persistent UUID for `bridgeDeviceId`; change the UUID if the underlying car is ever replaced.
- Test and discover under SmartSolar's socket integration setup, select Audi Charger, then select that device in the existing rule editor. Create any desired rules manually. Verify both transitions on a plugged-in car below target without changing the limit.

## Evidence and bounds

The relay checks that observations are coherent, rejects unsafe starts (unplugged, at target, or uncertain state), and never retries a write. It confirms a change only when the battery status report and power state advance after the command and both indicate the requested result. If not seen within the test window the result is uncertain, not success. It only rereads cached Home Assistant states while awaiting feedback, not the Audi cloud at the loop rate. The snapshot time guard is eight minutes. Home Assistant's aggregate Last Update is not the capture timestamp of an exact power sample; until a trusted per-sample timestamp exists, the shared five-minute idle-off safety guard will not act on this data. Power remains readable when the snapshot is recent.


## Verification

- dotnet test tests/SolarManagement.Integrations.Tests
- python -m unittest test_bridge -v from deploy/audi-charger (Linux for the Unix socket test)

The deployment may instead run the relay inside Home Assistant using ha_component plus bridge.py, as the smartsolar_audi_bridge custom component. This variant needs no Home Assistant account token; it mounts the same local-only socket and private bridge config, and uses the existing Audi integration for the pinned vehicle. Enable smartsolar_audi_bridge in configuration.yaml. Never run both relay alternatives against the same socket.
