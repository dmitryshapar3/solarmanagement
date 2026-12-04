import assert from "node:assert/strict";
import { test } from "node:test";
import React from "react";
import { act, create } from "react-test-renderer";
import type { Device } from "../src/core/api/types";
import { deviceComponents } from "./deviceComponentHarness";

const globals = globalThis as typeof globalThis & { __deviceUiAuth?: unknown; IS_REACT_ACT_ENVIRONMENT?: boolean };
const device: Device = {
  id: "charger", name: "Charger", category: null, online: true, isOn: false, stateKnown: false, currentPowerW: 0,
  operationalStatus: "error", operationalErrorCode: "audi_charging_error"
};
const api = {
  sessionEpoch: 0, onSessionChange: () => () => {},
  getDeviceDetails: async () => ({ id: device.id, name: device.name, device, supportsHistory: false, canSwitch: true, controllingRules: [] }),
  accountSecurity: { getPermissions: async () => ({ permissions: ["ControlDevices"] }) },
  socketCommands: { sessionEpoch: 0, subscribe: () => () => {}, get: () => null, isRunning: () => false }
};

function statusTexts(renderer: ReturnType<typeof create>) {
  return renderer.root.findAllByType("Text").map(item => [item.props.children].flat(Infinity).filter(Boolean).join(""));
}

test("mobile device tiles keep connection, operation and reported watts independent", async () => {
  globals.__deviceUiAuth = { api, isDemo: false }; globals.IS_REACT_ACT_ENVIRONMENT = true;
  let renderer: ReturnType<typeof create> | undefined;
  try {
    const { DeviceRow } = await deviceComponents();
    const props = { compact: true, onChanged: async () => {}, permissions: ["ControlDevices"] };
    await act(async () => { renderer = create(React.createElement(DeviceRow, { ...props, device })); });
    assert.ok(statusTexts(renderer!).includes("Online"));
    assert.ok(statusTexts(renderer!).includes("Device reported an error · 0 W"));
    assert.ok(!statusTexts(renderer!).join(" ").includes("audi_charging_error"));
    assert.equal(renderer!.root.findByType("NativeSwitch").props.disabled, true, "status does not mark the switch state known");
    const shellyFault: Device = { ...device, id: "plug", name: "Shelly", operationalErrorCode: "device_reported_error" };
    await act(async () => { renderer!.update(React.createElement(DeviceRow, { ...props, device: shellyFault })); });
    assert.ok(statusTexts(renderer!).includes("Device reported an error · 0 W"));
    assert.ok(!statusTexts(renderer!).join(" ").includes("device_reported_error"));
    const cases = [
      { status: "charging", watts: 2300, online: true, display: "Charging · 2.3 kW" },
      { status: "active", watts: 400, online: true, display: "Load active · 400 W" },
      { status: "idle", watts: 0, online: true, display: "Idle · 0 W" },
      { status: "unknown", watts: null, online: false, display: "Unknown" },
      { status: "provider-token-unexpected", watts: null, online: false, display: "Unknown" },
      { status: undefined, watts: null, online: false, display: "Unknown" },
    ] as const;
    for (const { status, watts, online, display } of cases) {
      const updated = { ...device, operationalStatus: status as Device["operationalStatus"], currentPowerW: watts, online };
      await act(async () => { renderer!.update(React.createElement(DeviceRow, { ...props, device: updated })); });
      const texts = statusTexts(renderer!);
      assert.ok(texts.includes(online ? "Online" : "Offline"));
      assert.ok(texts.includes(display), `Expected ${display}, saw ${texts.join(" ")}`);
      assert.ok(!texts.join(" ").includes("provider-token-unexpected"));
    }
  } finally { await act(async () => { renderer?.unmount(); }); delete globals.__deviceUiAuth; delete globals.IS_REACT_ACT_ENVIRONMENT; }
});

test("mobile device details surface a charging error while still online and at zero watts", async () => {
  globals.__deviceUiAuth = { api, isDemo: false }; globals.IS_REACT_ACT_ENVIRONMENT = true;
  let renderer: ReturnType<typeof create> | undefined;
  try {
    const { DeviceSheetScreen } = await deviceComponents();
    await act(async () => { renderer = create(React.createElement(DeviceSheetScreen, { route: { params: { id: device.id } }, navigation: { goBack() {} } })); });
    const texts = statusTexts(renderer!);
    assert.ok(texts.includes("Online"));
    assert.ok(texts.includes("Device reported an error · 0 W"));
    assert.ok(!texts.join(" ").includes("audi_charging_error"));
  } finally { await act(async () => { renderer?.unmount(); }); delete globals.__deviceUiAuth; delete globals.IS_REACT_ACT_ENVIRONMENT; }
});
