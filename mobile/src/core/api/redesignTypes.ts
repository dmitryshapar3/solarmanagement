export type EnergyBalanceBucket = {
  start: string; end: string; expectedHours: number; measuredHours: number; valuedHours: number;
  grossImportKwh: number | null; purchasedKwh: number | null; purchasePln: number | null; fixedFeesPln: number | null;
  exportCreditPln: number | null; netPln: number | null; knownNetPln: number | null; isPartial: boolean;
};
export type EnergyBalanceResponse = {
  sales: { start: string; end: string; today: string; timeZoneId: string; contractStartDate: string; dataError: string | null; priceError: string | null; updatedAt: string | null };
  tariff: import("./types").GridPurchaseRates;
  buckets: EnergyBalanceBucket[]; total: EnergyBalanceBucket; configured: boolean; fixedFeesDisplayPln?: number | null;
};

export type ProductionHour = { timestamp: string; actualKw: number | null; observedEnergyKwh: number | null; coveredSeconds: number; expectedSeconds: number; expectedKw: number | null; lowerKw: number | null; upperKw: number | null; partial: boolean };
export type ProductionDay = { date: string; observedEnergyKwh: number | null; coveredSeconds: number; expectedSeconds: number; expectedEnergyKwh: number | null; lowerEnergyKwh: number | null; upperEnergyKwh: number | null; partial: boolean };
export type ProductionView = { start: string; end: string; timeZoneId: string; date: string; today: string; hours: ProductionHour[]; days: ProductionDay[]; observedEnergyKwh: number | null; completedEnergyKwh: number | null; coveredSeconds: number; expectedSeconds: number; expectedEnergyKwh: number | null; bestHour: ProductionHour | null; currentHour: ProductionHour | null; sunrise: string | null; sunset: string | null; nextSunrise: string | null; forecastRetrievedAt: string | null; weatherError: string | null; actualError: string | null; partial: boolean;
  firstDate?: string; lastDate?: string; forecastAvailableFrom?: string | null; forecastAvailableThrough?: string | null;
  forecastIncomplete?: boolean; availableExpectedEnergyKwh?: number | null; bestForecastHour?: ProductionHour | null;
};
export type ActivityItem = { id: number; start: string; end: string; kind: string; ruleId: number | null; ruleName: string | null; deviceId: string | null; reasonCode: string | null; state: boolean | null; checkCount: number; socMin: number | null; socMax: number | null; solarMinWatts: number | null; solarMaxWatts: number | null; actorUserId: string | null; client: string | null };
export type ActivityFeed = { start: string; end: string; items: ActivityItem[]; nextCursor: string | null; summary: { switches: number; confirmedCommands: number; onSeconds: number | null; knownSeconds: number; expectedSeconds: number; partial: boolean } };
export type DeviceHistory = { start: string; end: string; intervals: { from: string; to: string; isOn: boolean | null; evidence: string }[]; onSeconds: number | null; knownSeconds: number; partial: boolean };
export type RuleEvaluation = { ruleId: number; configurationVersion: string | null; checkedAt: string | null; nextCheckAt: string | null; conditions: { kind: string; observed: number | null; threshold: number | null; status: string; reasonCode: string | null }[]; decision: string; state: string; freshness: string; sourceInverterId: string | null };
export type ReadingDetailsRow = { id: number; timestamp: string; inverterId: string | null; configurationRevision: number; runtimeGeneration: number; dataSource: string; batterySoc: number | null; batteryTemperature: number | null; batteryVoltage: number | null; batteryPower: number | null; batteryCurrent: number | null; solarProduction: number | null; gridConsumption: number | null; loadPower: number | null; solarObservedAt: string | null };
export type ReadingsView = { start: string; end: string; aggregate: string; items: ReadingDetailsRow[]; gaps: { from: string; to: string; reasonCode: string }[]; nextCursor: string | null; partial: boolean };
export type DeviceDetails = { id: string; name: string; device: import("./types").Device | null; providerId: string | null; providerDisplayName?: string | null; model: string | null; instanceId: string | null; sourceInverterId: string | null; phaseCount: number; controllingRules: import("./types").Rule[]; lastConfirmedSwitch: string | null; addedAt: string | null; canSwitch: boolean; supportsHistory: boolean };
export type ActivityCheck = { id: number; occurredAt: string; kind: string; reasonCode: string | null; state: boolean | null; batterySoc: number | null; solarWatts: number | null; configurationVersion: string | null; generation: number | null };
export type ActivityChecks = { items: ActivityCheck[]; nextCursor: string | null };
