import assert from "node:assert/strict";
import { test } from "node:test";
import React from "react";
import { act, create } from "react-test-renderer";
import { ApiClient } from "../src/core/api/ApiClient";
import { DeyeSolarApi } from "../src/core/api/DeyeSolarApi";
import type { Device } from "../src/core/api/types";
import { deviceComponents } from "./deviceComponentHarness";

const globals = globalThis as typeof globalThis & { __deviceUiAuth?: unknown; IS_REACT_ACT_ENVIRONMENT?: boolean };
const device: Device = { id: "charger/one", name: "Charger", category: null, online: false, stateKnown: false, isOn: false, currentPowerW: null };

test("refresh tile probes only its target even when offline, guards duplicates and rereads only after success", async () => {
  const calls: { path: string; method: string; body: string | undefined; authorization: string }[] = [];
  let release!: () => void;
  const pending = new Promise<void>(resolve => { release = resolve; });
  let fail = false, reloads = 0;
  const api = new DeyeSolarApi(new ApiClient({ baseUrl: "https://solar.example", token: "owner", transport: async (url, init) => {
    calls.push({ path: new URL(url).pathname, method: init.method, body: init.body, authorization: init.headers.Authorization! });
    if (fail) return { status: 429, ok: false, text: async () => '{"message":"Try refreshing again later."}' };
    await pending;
    return { status: 200, ok: true, text: async () => JSON.stringify({ device }) };
  } }));
  globals.__deviceUiAuth = { api, isDemo: false }; globals.IS_REACT_ACT_ENVIRONMENT = true;
  let renderer: ReturnType<typeof create> | undefined;
  try {
    const { DeviceRow } = await deviceComponents();
    const props = { device, onChanged: async () => assert.fail("Refresh must not call the switch reload"), onRefreshed: async () => { reloads++; } };
    const rows = (permissions: string[]) => React.createElement(React.Fragment, null,
      React.createElement(DeviceRow, { ...props, permissions }),
      React.createElement(DeviceRow, { ...props, device: { ...device, id: "neighbor" }, permissions }));
    await act(async () => { renderer = create(rows(["Read", "ControlDevices"])); });
    const buttons = () => renderer!.root.findAllByType("Pressable").filter(item => item.props.accessibilityLabel === "Refresh device");
    await act(async () => { const press = buttons()[0]!.props.onPress; press(); press(); });
    assert.equal(buttons()[0]!.props.accessibilityState.busy, true);
    assert.equal(buttons()[1]!.props.accessibilityState.busy, false);
    assert.deepEqual(calls, [{ path: "/api/v2/devices/charger%2Fone/refresh", method: "POST", body: undefined, authorization: "Bearer owner" }]);
    assert.equal(reloads, 0);
    await act(async () => { release(); await pending; });
    assert.equal(buttons()[0]!.props.accessibilityState.busy, false);
    assert.equal(reloads, 1);
    fail = true;
    await act(async () => { buttons()[0]!.props.onPress(); });
    assert.equal(reloads, 1);
    assert.match(renderer!.root.findAllByType("ErrorBanner")[0]!.props.message, /Try refreshing again later/);
    await act(async () => { renderer!.update(rows(["Read"])); });
    assert.equal(buttons().length, 0);
  } finally { await act(async () => { renderer?.unmount(); }); delete globals.__deviceUiAuth; delete globals.IS_REACT_ACT_ENVIRONMENT; }
});

test("device details can refresh without invoking either switch command", async () => {
  const calls: string[] = [];
  const details = () => ({ id: device.id, name: device.name, device, controllingRules: [], supportsHistory: false, canSwitch: false });
  const api = {
    sessionEpoch: 0, onSessionChange: () => () => {},
    getDeviceDetails: async () => { calls.push("GET details"); return details(); },
    refreshDevice: async (id: string, signal: AbortSignal) => { assert.equal(id, device.id); assert.equal(signal.aborted, false); calls.push("POST refresh"); return details(); },
    accountSecurity: { getPermissions: async () => ({ permissions: ["ControlDevices"] }) },
    socketCommands: { sessionEpoch: 0, subscribe: () => () => {}, get: () => null, isRunning: () => false, send: async () => assert.fail("Refresh must not switch charging") }
  };
  globals.__deviceUiAuth = { api, isDemo: false }; globals.IS_REACT_ACT_ENVIRONMENT = true;
  let renderer: ReturnType<typeof create> | undefined;
  try {
    const { DeviceSheetScreen } = await deviceComponents();
    await act(async () => { renderer = create(React.createElement(DeviceSheetScreen, { route: { params: { id: device.id } }, navigation: { goBack() {} } })); });
    const button = renderer!.root.findAllByType("button").find(item => item.props.label === "Refresh device")!;
    await act(async () => { button.props.onPress(); });
    assert.deepEqual(calls, ["GET details", "POST refresh", "GET details"]);
  } finally { await act(async () => { renderer?.unmount(); }); delete globals.__deviceUiAuth; delete globals.IS_REACT_ACT_ENVIRONMENT; }
});
