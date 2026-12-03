export function parseSettingNumber(value: string): number {
  if (!value.trim()) return Number.NaN;
  return Number(value.trim().replace(",", "."));
}
export function settingNumberError(value: number, minimum: number, maximum: number, integer = false): string | null {
  if (!Number.isFinite(value) || integer && !Number.isInteger(value)) return integer ? "Enter a whole number." : "Enter a valid number.";
  return value < minimum || value > maximum ? "Use a value between {0} and {1}." : null;
}
export function settingBearingError(value: number, stored?: number): string | null {
  if (value === 360 && stored === 360) return null;
  return settingNumberError(value, 0, 360) ?? (value === 360 ? "Use a value between {0} and {1}." : null);
}
export function panelCountError(value?: number | null): string | null {
  return value == null || Number.isInteger(value) && value >= 0 && value <= 1000 ? null : "Enter a whole panel count from 0 to 1000, or leave it blank if unknown.";
}
export function panelsPerRowError(value?: number | null, count?: number | null): string | null {
  return value == null || Number.isInteger(value) && value >= 0 && value <= 1000 && !(count != null && count > 0 && value > count) ? null : "Use 0 for automatic rows. A positive row size cannot exceed the panel count.";
}
// Matches the server's nonnegative gross grid purchase rates and decimal limits.
export const purchaseMonthlyMaximum = 100000;
export const purchaseUnitMaximum = 1000;
const invalidPurchaseRate = "Enter valid nonnegative electricity purchase rates, or leave them blank.";

export function purchaseRateError(value: number | null | undefined, maximum: number, precision: number): string | null {
  return value == null || Number.isFinite(value) && value >= 0 && value <= maximum
    && Number(value.toFixed(precision)) === value ? null : invalidPurchaseRate;
}

export function parsePurchaseRate(value: string, maximum: number, precision: number): number | null {
  const text = value.trim();
  if (!text) return null;
  // Accept ordinary dot/comma decimals, not grouping, signs, hexadecimal or scientific notation.
  if (!/^(?:\d+(?:[.,]\d*)?|[.,]\d+)$/.test(text)) return Number.NaN;
  const normalized = text.replace(",", ".");
  // Reject excess significant fractional digits before JS can round them silently.
  const fraction = normalized.split(".")[1]?.replace(/0+$/, "") ?? "";
  const result = Number(normalized);
  return fraction.length <= precision && !purchaseRateError(result, maximum, precision) ? result : Number.NaN;
}

export function settingTimeZoneError(value: string): string | null {
  if (!value.trim()) return "Choose a valid time zone.";
  try { new Intl.DateTimeFormat("en", { timeZone: value }); return null; }
  catch { return "Choose a valid time zone."; }
}
export function settingContractDateError(value: string): string | null {
  const parsed = /^\d{4}-\d{2}-\d{2}$/.test(value) ? Date.parse(`${value}T00:00:00Z`) : Number.NaN;
  return Number.isFinite(parsed) && new Date(parsed).toISOString().slice(0, 10) === value && value >= "2000-01-01" ? null : "Enter a contract start date from 2000 onwards as YYYY-MM-DD.";
}
