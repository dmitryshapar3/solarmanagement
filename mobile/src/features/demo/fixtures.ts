import { currentReportingMonth, reportingMonthWindow } from "../energy/energySelection";
import type {
  Device, ExportSaleBucket, ExportSalesPeriod, ExportSalesResult, GridPurchaseRates,
  InverterData, Reading, Rule, RuleRunLog, Settings, SolarEstimateState, SolarHistoryPeriod, SolarHistoryResult, SolarSiteSettings
} from "../../core/api/types";
import type { EnergyBalanceBucket, EnergyBalanceResponse } from "../../core/api/redesignTypes";
import { addDays, movePeriod, periodAnchor, zonedDate } from "../energy/chartPolicy";

export const DEMO_API_BASE_URL = "https://demo.invalid";
export const DEMO_USERNAME = "Demo";

export type DemoState = {
  devices: Device[];
  deviceRatedPowerW: Record<string, number>;
  rules: Rule[];
  settings: Settings;
  site: SolarSiteSettings;
  runs: RuleRunLog[];
};

export function createDemoState(now: Date): DemoState {
  const timestamp = now.toISOString();
  const devices: Device[] = [
    { id: "b5dce685-8c30-4d48-b26b-4d267b8bf5a1", name: "Demo water heater", category: "Socket", online: true, isOn: true, stateKnown: true, currentPowerW: 850 },
    { id: "9ac23f08-1bb3-44b4-8d4b-4f52136859ae", name: "Demo garden lights", category: "Socket", online: true, isOn: false, stateKnown: true, currentPowerW: 0 }
  ];
  const rules: Rule[] = [
    {
      id: 1, configurationVersion: "1".padStart(64, "0"), sourceInverterId: null, name: "Demo solar surplus", entityId: devices[0]!.id, enabled: true,
      socTurnOnThreshold: 75, useSeparateSocTurnOffThreshold: true, socTurnOffThreshold: 55,
      useSolarProductionThreshold: true, minAverageSolarProductionWatts: 1800,
      cooldownMinutes: 10, intervalSeconds: 60, activeFrom: "08:00", activeTo: "18:00",
      currentState: true, currentStateChangedAt: new Date(now.getTime() - 40 * 60000).toISOString(), lastEvaluated: timestamp
    },
    {
      id: 2, configurationVersion: "2".padStart(64, "0"), sourceInverterId: null, name: "Demo battery reserve", entityId: devices[1]!.id, enabled: false,
      socTurnOnThreshold: 85, useSeparateSocTurnOffThreshold: true, socTurnOffThreshold: 65,
      useSolarProductionThreshold: false, minAverageSolarProductionWatts: 2000,
      cooldownMinutes: 15, intervalSeconds: 60, activeFrom: null, activeTo: null,
      currentState: false, currentStateChangedAt: new Date(now.getTime() - 90 * 60000).toISOString(), lastEvaluated: timestamp
    }
  ];
  return {
    devices, rules, deviceRatedPowerW: { [devices[0]!.id]: 850, [devices[1]!.id]: 45 },
    settings: {
      polling: { intervalSeconds: 30 }, display: { timeZoneId: "Europe/Warsaw" }
    },
    site: {
      selectedDeviceSn: "DEMO-INVERTER-001",
      gridPurchase: { monthlyFeePln: 36, pricePlnPerKwh: 0.9 },
      solarEstimate: { latitude: 50, longitude: 20, locationLabel: "Demo rooftop", timeZoneId: "Europe/Warsaw",
        roof1Kwp: 3.5, roof2Kwp: 3, roof1Tilt: 25, roof2Tilt: 25, roof1Azimuth: 180, roof2Azimuth: 90, roof1PanelCount: 8, roof2PanelCount: 7, roof1PanelsPerRow: 4, roof2PanelsPerRow: 4, deyeSolarPowerIsPvDcConfirmed: true, deyeSolarPowerConfirmedDeviceSn: "DEMO-INVERTER-001" },
      solarSales: { contractStartDate: "2026-01-01", timeZoneId: "Europe/Warsaw", payNegativePrices: false, priceSource: "pse", manualPricePlnPerKwh: 0, priceFeedUrl: "" }
    },
    runs: Array.from({ length: 16 }, (_, index): RuleRunLog => ({
      id: index + 1, timestamp: new Date(now.getTime() - (index * 25 + 5) * 60000).toISOString(),
      ruleName: rules[index % 2]!.name, action: index % 3 === 0 ? "NO_CHANGE" : index % 2 === 0 ? "ON" : "OFF",
      conditionKey: "demo", reason: "Synthetic demonstration history; no hardware was contacted.",
      batterySoc: 76 + index % 8, solarProduction: 2400 + index % 5 * 180, batteryPower: -420
    }))
  };
}

const hourFormatters = new Map<string, Intl.DateTimeFormat>();
function localHour(date: Date, timeZone: string): number {
  let formatter = hourFormatters.get(timeZone);
  if (!formatter) {
    formatter = new Intl.DateTimeFormat("en-GB", { timeZone, hour: "2-digit", hourCycle: "h23" });
    hourFormatters.set(timeZone, formatter);
  }
  return Number(formatter.format(date));
}

// These curves are illustrative fixtures, not weather or billing calculations.
function solarKw(date: Date, timeZone: string): number {
  const hour = localHour(date, timeZone);
  return Number((Math.max(0, Math.sin(Math.PI * (hour - 6) / 12)) * (hour >= 6 && hour <= 18 ? 5.2 : 0)).toFixed(2));
}

function midnight(date: string, timeZone: string): Date {
  const target = Date.parse(`${date}T00:00:00Z`);
  if (!Number.isFinite(target) || new Date(target).toISOString().slice(0, 10) !== date) throw new Error("Invalid demo date.");
  let instant = target;
  const formatter = new Intl.DateTimeFormat("en-GB", {
    timeZone, year: "numeric", month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit", second: "2-digit", hourCycle: "h23"
  });
  for (let attempt = 0; attempt < 3; attempt++) {
    const parts = formatter.formatToParts(new Date(instant));
    const get = (name: string) => parts.find(part => part.type === name)?.value ?? "00";
    const represented = Date.parse(`${get("year")}-${get("month")}-${get("day")}T${get("hour")}:${get("minute")}:${get("second")}Z`);
    instant += target - represented;
  }
  return new Date(instant);
}

export function demoInverter(now: Date, timeZone: string): InverterData {
  const solarProduction = Math.round(solarKw(now, timeZone) * 900);
  return {
    inverterId: "766ce5fb-f18b-4438-8718-d837397a7c78", solarObservedAt: now.toISOString(), gridObservedAt: now.toISOString(),
    solarDeviceSn: "DEMO-INVERTER-001", gridDeviceSn: "DEMO-INVERTER-001",
    batterySocValid: true, batteryPowerValid: true, batteryTemperatureValid: true, batteryVoltageValid: true,
    batteryCurrentValid: true, loadPowerValid: true, gridPowerValid: true, solarPowerValid: true,
    batterySoc: 78, batteryTemperature: 24.5, batteryVoltage: 51.8,
    batteryPower: solarProduction > 1000 ? -420 : 420, batteryCurrent: 8.1,
    solarProduction, gridConsumption: solarProduction > 1000 ? -Math.round(solarProduction * .4) : 180,
    loadPower: 1240, timestamp: now.toISOString(), dataSource: "Demo · synthetic data"
  };
}

export function demoEstimate(now: Date, timeZone: string): SolarEstimateState {
  const power = solarKw(now, timeZone);
  const estimate = {
    timestamp: now.toISOString(), calculatedAt: now.toISOString(), basis: 0 as const,
    centralKw: power, lowerKw: Number((power * .8).toFixed(2)), upperKw: Number((power * 1.2).toFixed(2)),
    totalKwp: 6.5, weatherMissing: false,
    observation: { timestamp: now.toISOString(), kind: 1 as const, retrievedAt: now.toISOString(), weatherTimestamp: now.toISOString() }
  };
  return {
    estimate, comparisonEstimate: estimate,
    comparison: { status: 1, actual: { timestamp: now.toISOString(), powerKw: power * .9, basis: 0 }, deviationKw: -power * .1, deviationPercent: power ? -10 : 0, reason: null },
    refreshFailed: false, lastSuccessAt: now.toISOString(), error: null
  };
}

export function demoSolarHistory(period: SolarHistoryPeriod, date: string | undefined, now: Date, timeZone: string): SolarHistoryResult {
  const today = zonedDate(now, timeZone);
  const selectedDate = date ?? today;
  const days = period === "Week" ? 7 : period === "Month" ? 30 : 1;
  const start = midnight(addDays(selectedDate, 1 - days), timeZone);
  const end = midnight(addDays(selectedDate, 1), timeZone);
  const points = [];
  for (let instant = start.getTime(); instant < end.getTime(); instant += 3600000) {
    const timestamp = new Date(instant);
    const power = solarKw(timestamp, timeZone);
    points.push({
      timestamp: timestamp.toISOString(), possible: { lowerKw: Number((power * .8).toFixed(2)), upperKw: Number((power * 1.2).toFixed(2)) },
      actualKw: instant <= now.getTime() ? Number((power * (.88 + .04 * Math.sin(instant / 3600000))).toFixed(2)) : null
    });
  }
  return { start: start.toISOString(), end: end.toISOString(), timeZoneId: timeZone, points, weatherError: null, actualError: null, selectedDate, today };
}

export function demoReadings(hours: number, now: Date, timeZone: string): Reading[] {
  return Array.from({ length: Math.min(500, Math.max(1, Math.ceil(hours * 4))) }, (_, index) => {
    const date = new Date(now.getTime() - index * 15 * 60000);
    return { ...demoInverter(date, timeZone), id: index + 1, batterySoc: 74 + index % 10 };
  });
}

export function demoSales(period: ExportSalesPeriod, date: string, now: Date, timeZone: string, custom?: { from: string; through: string }, reportingStart = 1): ExportSalesResult {
  const calendarPeriod = period === "Month" || period === "Year" ? period : "Day";
  const report = period === "Month" ? reportingMonthWindow(date, reportingStart) : undefined;
  const anchor = report ? report.from : period === "Custom" ? custom?.from ?? date : period === "Week" ? addDays(date, -6)
    : period === "RollingMonth" ? addDays(date, -29) : periodAnchor(date, calendarPeriod);
  const throughDate = report ? addDays(report.through, 1) : period === "Custom" ? addDays(custom?.through ?? date, 1)
    : period === "Week" || period === "RollingMonth" ? addDays(date, 1) : movePeriod(anchor, calendarPeriod, 1);
  const start = midnight(anchor, timeZone);
  const end = midnight(throughDate, timeZone);
  const currentStart = Math.floor(now.getTime() / 3600000) * 3600000;
  const bucket = (from: Date, through: Date): ExportSaleBucket => {
    let exportKwh = 0;
    let expectedHours = 0;
    for (let instant = from.getTime(); instant + 3600000 <= Math.min(through.getTime(), currentStart); instant += 3600000) {
      exportKwh += solarKw(new Date(instant), timeZone) * .4;
      expectedHours++;
    }
    return {
      start: from.toISOString(), end: through.toISOString(), exportKwh: expectedHours ? rounded(exportKwh) : null,
      creditedExportKwh: expectedHours ? rounded(exportKwh * .95) : null,
      energyValuePln: expectedHours ? rounded(exportKwh * .52) : null,
      estimatedDepositPln: expectedHours ? rounded(exportKwh * .52 * 1.23) : null,
      expectedHours, observedHours: expectedHours, valuedHours: expectedHours
    };
  };
  const buckets: ExportSaleBucket[] = [];
  if (period === "Day") {
    for (let instant = start.getTime(); instant < end.getTime(); instant += 3600000) buckets.push(bucket(new Date(instant), new Date(instant + 3600000)));
  } else {
    for (let cursor = anchor; cursor < throughDate;) {
      const next = calendarPeriod === "Year" ? movePeriod(cursor, "Month", 1) : addDays(cursor, 1);
      buckets.push(bucket(midnight(cursor, timeZone), midnight(next, timeZone)));
      cursor = next;
    }
  }
  const totals = bucket(start, end);
  const hasCurrent = now.getTime() >= start.getTime() && now.getTime() < end.getTime();
  const seconds = Math.floor((now.getTime() - currentStart) / 1000);
  const currentExport = solarKw(new Date(currentStart), timeZone) * .4 * seconds / 3600;
  return {
    request: { period: period === "Day" ? 0 : period === "Month" ? 1 : period === "Year" ? 2 : period === "Custom" ? 3 : period === "Week" ? 4 : 5, date, from: period === "Custom" ? anchor : null, through: period === "Custom" ? custom?.through ?? date : null },
    today: zonedDate(now, timeZone), contractStartDate: "2000-01-01", timeZoneId: timeZone, ...totals, buckets,
    hours: Array.from({ length: Math.max(0, Math.floor((Math.min(end.getTime(), currentStart) - start.getTime()) / 3600000)) }, (_, index) => {
      const from = new Date(start.getTime() + index * 3600000); const measured = bucket(from, new Date(from.getTime() + 3600000));
      return { start: from.toISOString(), exportKwh: measured.exportKwh, importKwh: measured.exportKwh === null ? null : (measured.exportKwh - (measured.creditedExportKwh ?? 0)), creditedExportKwh: measured.creditedExportKwh,
        energyValuePln: measured.energyValuePln, observedSeconds: 3600, averagePricePlnPerKwh: .52 / .95, marketAveragePricePlnPerKwh: .52 / .95 };
    }), missingPriceHours: [],
    dataError: null, priceError: null, updatedAt: now.toISOString(), isPartial: false,
    currentHour: hasCurrent ? {
      start: new Date(currentStart).toISOString(), observedThrough: now.toISOString(), exportKwh: rounded(currentExport),
      creditedExportKwh: rounded(currentExport * .95), energyValuePln: rounded(currentExport * .52),
      estimatedDepositPln: rounded(currentExport * .52 * 1.23), observedSeconds: seconds
    } : null
  };
}

/** Offline sample only. Live balances are always calculated on the server. */
export function demoBalance(sales: ExportSalesResult, tariff: GridPurchaseRates): EnergyBalanceResponse {
  function sample(input: ExportSaleBucket): EnergyBalanceBucket {
    let bought = 0;
    for (let h = 0; h < input.expectedHours; h++) {
      const hour = new Date(Date.parse(input.start) + h * 3600000);
      bought += Math.max(0, .66 - solarKw(hour, sales.timeZoneId) * .55);
    }
    const available = input.expectedHours > 0;
    const purchase = available && tariff.pricePlnPerKwh != null ? bought * tariff.pricePlnPerKwh : null;
    let fees: number | null = available && tariff.monthlyFeePln != null ? 0 : null;
    const through = Date.parse(input.end);
    const asOf = Date.parse(sales.updatedAt ?? sales.end);
    if (tariff.monthlyFeePln != null) {
      let day = zonedDate(new Date(input.start), sales.timeZoneId);
      for (let at = midnight(day, sales.timeZoneId).getTime(); at < through && at <= asOf;
        day = addDays(day, 1), at = midnight(day, sales.timeZoneId).getTime()) {
        if (at < Date.parse(input.start)) continue;
        const reportingStart = tariff.reportingMonthStartDay ?? 1;
        if (reportingMonthWindow(currentReportingMonth(day, reportingStart), reportingStart).from === day)
          fees = (fees ?? 0) + tariff.monthlyFeePln;
      }
    }
    const net = purchase !== null && fees !== null && input.estimatedDepositPln !== null
      ? purchase + fees - input.estimatedDepositPln : null;
    return { start: input.start, end: input.end, expectedHours: input.expectedHours, measuredHours: input.observedHours,
      valuedHours: input.valuedHours, purchasedKwh: available ? bought : null, grossImportKwh: available ? bought : null,
      purchasePln: purchase, fixedFeesPln: fees, exportCreditPln: input.estimatedDepositPln,
      netPln: net, knownNetPln: net, isPartial: input.valuedHours < input.expectedHours };
  }
  const { start, end, today, timeZoneId, contractStartDate, dataError, priceError, updatedAt } = sales;
  return { sales: { start, end, today, timeZoneId, contractStartDate, dataError, priceError, updatedAt },
    tariff, buckets: sales.buckets.map(sample), total: sample(sales),
    fixedFeesDisplayPln: sales.request.period === 0
      ? Date.parse(start) <= Date.parse(updatedAt ?? end) ? tariff.monthlyFeePln ?? null : null
      : sample(sales).fixedFeesPln,
    configured: tariff.monthlyFeePln != null && tariff.pricePlnPerKwh != null };
}

function rounded(value: number): number { return Number(value.toFixed(2)); }

export function demoProductionDates(period: SolarHistoryPeriod, selected: string, custom?: { from: string; through: string }, reportingStart = 1) {
  if (period === "CalendarMonth") { const { from, through } = reportingMonthWindow(selected, reportingStart); return { firstDate: from, lastDate: through }; }
  const firstDate = period === "Custom" ? custom?.from ?? selected
    : addDays(selected, period === "Week" ? -6 : period === "Month" ? -29 : 0);
  const lastDate = period === "Custom" ? custom?.through ?? selected : selected;
  return { firstDate, lastDate };
}

export function demoProduction(period: SolarHistoryPeriod, date: string | undefined, now: Date, timeZone: string,
  custom?: { from: string; through: string }, reportingStart = 1): import("../../core/api/redesignTypes").ProductionView {
  const today = zonedDate(now, timeZone);
  const { firstDate, lastDate } = demoProductionDates(period, date ?? today, custom, reportingStart);
  const start = midnight(firstDate, timeZone); const end = midnight(addDays(lastDate, 1), timeZone);
  const completedThrough = Math.floor(now.getTime() / 3600000) * 3600000;
  const forecastThrough = addDays(today, 15);
  const hours: import("../../core/api/redesignTypes").ProductionHour[] = [];
  const observed = new Map<string, { energy: number | null; seconds: number }>();
  for (let at = start.getTime(); at < end.getTime(); at += 3600000) {
    const timestamp = new Date(at).toISOString(); const power = solarKw(new Date(at), timeZone);
    const elapsed = Math.max(0, Math.min(3600, (now.getTime() - at) / 1000));
    const actual = rounded(power * (.88 + .04 * Math.sin(at / 3600000)));
    const expectedKw = zonedDate(new Date(at), timeZone) <= forecastThrough ? power : null;
    observed.set(timestamp, { energy: elapsed > 0 ? actual * elapsed / 3600 : null, seconds: elapsed });
    hours.push({ timestamp, actualKw: at < completedThrough ? actual : null, observedEnergyKwh: at < completedThrough ? actual : null,
      coveredSeconds: at < completedThrough ? 3600 : 0, expectedSeconds: 3600, expectedKw,
      lowerKw: expectedKw === null ? null : rounded(expectedKw * .8), upperKw: expectedKw === null ? null : rounded(expectedKw * 1.2),
      partial: at >= completedThrough });
  }
  const daily = new Map<string, typeof hours>();
  for (const hour of hours) { const day = zonedDate(new Date(hour.timestamp), timeZone); const rows = daily.get(day) ?? []; rows.push(hour); daily.set(day, rows); }
  const sum = (values: (number | null)[]) => values.some(value => value !== null) ? values.reduce<number>((total, value) => total + (value ?? 0), 0) : null;
  const days = [...daily].map(([date, points]) => ({ date,
    observedEnergyKwh: sum(points.map(point => observed.get(point.timestamp)!.energy)),
    coveredSeconds: points.reduce((total, point) => total + observed.get(point.timestamp)!.seconds, 0),
    expectedSeconds: points.reduce((total, point) => total + observed.get(point.timestamp)!.seconds, 0),
    expectedEnergyKwh: points.every(point => point.expectedKw !== null) ? sum(points.map(point => point.expectedKw)) : null,
    lowerEnergyKwh: points.every(point => point.lowerKw !== null) ? sum(points.map(point => point.lowerKw)) : null,
    upperEnergyKwh: points.every(point => point.upperKw !== null) ? sum(points.map(point => point.upperKw)) : null,
    partial: midnight(addDays(date, 1), timeZone).getTime() > now.getTime() }));
  const current = hours.find(point => Date.parse(point.timestamp) === completedThrough);
  const currentHour = current ? { ...current, observedEnergyKwh: observed.get(current.timestamp)!.energy,
    coveredSeconds: observed.get(current.timestamp)!.seconds, expectedSeconds: observed.get(current.timestamp)!.seconds } : null;
  const available = hours.filter(hour => hour.expectedKw !== null);
  const expected = days.map(day => day.expectedEnergyKwh);
  const sunrise = lastDate <= forecastThrough ? new Date(midnight(lastDate, timeZone).getTime() + 6 * 3600000).toISOString() : null;
  const sunset = lastDate <= forecastThrough ? new Date(midnight(lastDate, timeZone).getTime() + 18 * 3600000).toISOString() : null;
  return { start: start.toISOString(), end: end.toISOString(), timeZoneId: timeZone, date: lastDate, today, firstDate, lastDate, hours, days,
    observedEnergyKwh: sum(days.map(day => day.observedEnergyKwh)), completedEnergyKwh: sum(hours.map(hour => hour.observedEnergyKwh)),
    coveredSeconds: days.reduce((total, day) => total + day.coveredSeconds, 0), expectedSeconds: days.reduce((total, day) => total + day.expectedSeconds, 0),
    expectedEnergyKwh: expected.every(value => value !== null) ? sum(expected) : null, availableExpectedEnergyKwh: sum(expected),
    forecastIncomplete: expected.some(value => value === null), forecastAvailableFrom: available[0] ? zonedDate(new Date(available[0].timestamp), timeZone) : null,
    forecastAvailableThrough: available.at(-1) ? zonedDate(new Date(available.at(-1)!.timestamp), timeZone) : null,
    bestHour: hours.filter(hour => hour.actualKw !== null).sort((a, b) => b.actualKw! - a.actualKw!)[0] ?? null,
    bestForecastHour: available.slice().sort((a, b) => b.expectedKw! - a.expectedKw!)[0] ?? null,
    currentHour, sunrise, sunset, nextSunrise: lastDate < forecastThrough ? new Date(midnight(addDays(lastDate, 1), timeZone).getTime() + 6 * 3600000).toISOString() : null,
    forecastRetrievedAt: available.length ? now.toISOString() : null, weatherError: null, actualError: null, partial: now.getTime() < end.getTime() };
}
