import { useCallback, useEffect, useMemo, useRef, useState, type ReactNode } from "react";
import { Alert, View } from "react-native";
import { useNavigation, usePreventRemove, type NavigationProp } from "@react-navigation/native";
import * as Location from "expo-location";
import { File, Paths } from "expo-file-system";
import * as Sharing from "expo-sharing";
import { Check, LocateFixed, Plug, User } from "lucide-react-native";
import { AppButton, Card, DataRow, EmptyState, ErrorBanner, Group, Header, LoadingState, NavigationRow, NativeSwitch, Screen, SectionTitle, SegmentedControl, StatusPill, SwitchRow, TextField, ThemedText as Text } from "../../core/components";
import { useAuth } from "../../application/AuthContext";
import { useLanguage } from "../../application/LanguageContext";
import { useScopedAction } from "../../application/useScopedAction";
import type { HomeStackParamList, RootStackParamList } from "../../application/navigationTypes";
import type { AccountSecurityProof } from "../../core/api/AccountSecurityApi";
import type { IntegrationInstance, IntegrationProvider } from "../../core/api/IntegrationApi";
import type { VerificationChannel, VerificationResponse } from "../../core/api/types";
import { formatDateTime, formatNumber, setDisplayTimeZone } from "../../core/format";
import { useTheme } from "../../ui/theme/ThemeProvider";
import { CompassBearing } from "../../ui/forms/CompassBearing";
import { RoofSunDiagram } from "../../ui/forms/RoofSunDiagram";
import { accountApi, type AccountMethods, type AccountPreferences, type AccountProfile, type AccountSession } from "../auth/accountApi";
import { AccountProofForm } from "../auth/AccountProofForm";
import { appleIdentity } from "../auth/appleSignIn";
import { googleSignIn } from "../auth/googleSignIn";
import { useInstallationSettings } from "./settingsResource";
import { LanguageDropdown } from "./LanguageDropdown";
import { validPriceFeedUrl } from "./exportPricingValidation";
import { panelCountError, panelsPerRowError, parsePurchaseRate, parseSettingNumber, purchaseMonthlyMaximum, purchaseRateError, purchaseUnitMaximum, settingBearingError, settingContractDateError, settingNumberError, settingTimeZoneError } from "./formValidation";

type Navigation = NavigationProp<HomeStackParamList & RootStackParamList>;
function useDiscardGuard(dirty: boolean) {
  const navigation = useNavigation<Navigation>(); const { t } = useLanguage();
  usePreventRemove(dirty, ({ data }) => Alert.alert(t("Discard changes?"), t("Your unsaved changes will be lost."), [{ text: t("Keep editing"), style: "cancel" }, { text: t("Discard"), style: "destructive", onPress: () => navigation.dispatch(data.action) }]));
}
function SettingNumberField({ value, onValue, minimum, maximum, integer = false, isBearing = false, legacyBearing, invalidMessage, ...props }: { value: number; onValue(value: number): void; minimum: number; maximum: number; integer?: boolean; isBearing?: boolean; legacyBearing?: number; invalidMessage?: string; label: string; unit?: string; editable?: boolean }) {
  const { t } = useLanguage(); const [text, setText] = useState(Number.isFinite(value) ? String(value) : ""); const [focused, setFocused] = useState(false);
  useEffect(() => { if (!focused || !Object.is(parseSettingNumber(text), value)) setText(Number.isFinite(value) ? String(value) : ""); }, [value, focused, text]);
  const error = isBearing ? settingBearingError(value, legacyBearing) : settingNumberError(value, minimum, maximum, integer);
  return <View onTouchStart={() => setFocused(true)}><TextField {...props} value={text} onChangeText={next => { setFocused(true); setText(next); onValue(parseSettingNumber(next)); }} onBlur={() => setFocused(false)} error={error ? invalidMessage ? t(invalidMessage) : t(error, minimum, maximum) : null} keyboardType="numbers-and-punctuation" /></View>;
}
function SettingPanelField({ value, onValue, count, rows = false, editable }: { value?: number | null; onValue(value: number | null): void; count?: number | null; rows?: boolean; editable: boolean }) {
  const { t } = useLanguage(); const [text, setText] = useState(value == null ? rows ? "0" : "" : String(value)); const [focused, setFocused] = useState(false);
  useEffect(() => { if (!focused) setText(value == null ? rows ? "0" : "" : Number.isFinite(value) ? String(value) : ""); }, [value, focused, rows]);
  const error = rows ? panelsPerRowError(value, count) : panelCountError(value);
  return <TextField label={rows ? "Panels per row" : "Panel count"} value={text} editable={editable} keyboardType="number-pad" helper={rows ? "0 = automatic row layout." : "Enter the panel count for each roof to show its panels."} error={error ? t(error) : null} onChangeText={next => { setFocused(true); setText(next); onValue(next.trim() ? parseSettingNumber(next) : rows ? 0 : null); }} onBlur={() => setFocused(false)} />;
}
function SettingOptionalPurchaseRate({ value, onValue, maximum, precision, label, unit, editable }: {
  value?: number | null; onValue(value: number | null): void; maximum: number; precision: number; label: string; unit: string; editable: boolean;
}) {
  const { t } = useLanguage();
  const format = (number?: number | null) => number == null || !Number.isFinite(number) ? "" : String(number);
  const [text, setText] = useState(() => format(value));
  useEffect(() => {
    if (!Object.is(parsePurchaseRate(text, maximum, precision), value ?? null)) setText(format(value));
  }, [value, text, maximum, precision]);
  const error = purchaseRateError(value, maximum, precision);
  return <TextField label={label} unit={unit} editable={editable} maxLength={24} keyboardType="decimal-pad" value={text}
    error={error ? t(error) : null} onChangeText={next => { if (!editable) return; setText(next); onValue(parsePurchaseRate(next, maximum, precision)); }} />;
}
function InstallationForm({ title, resource: r, children, invalid = false }: { title: string; resource: ReturnType<typeof useInstallationSettings>; children: ReactNode; invalid?: boolean }) {
  const { t } = useLanguage(); const navigation = useNavigation<Navigation>(); useDiscardGuard(r.dirty);
  const disabled = invalid || r.loading || !r.draft || !r.dirty || !r.canEdit || Boolean(r.busy); const epoch = r.api.sessionEpoch;
  const current = useRef({ resource: r, epoch, disabled }); current.current = { resource: r, epoch, disabled };
  const save = useCallback(() => { const latest = current.current; if (latest.disabled || latest.resource.api !== r.api || latest.epoch !== epoch || r.api.sessionEpoch !== epoch) return; void latest.resource.save(); }, [r.api, epoch]);
  useEffect(() => { navigation.setOptions({ headerRight: () => <AppButton label="Save" compact variant="ghost" loading={r.busy === "save"} disabled={disabled} onPress={save} /> }); return () => navigation.setOptions({ headerRight: undefined }); }, [navigation, save, disabled, r.busy, t]);
  const refresh = async () => { if (!r.dirty) { await r.load(); return; } await new Promise<void>(resolve => Alert.alert(t("Discard changes?"), t("Reloading replaces your unsaved changes."), [{ text: t("Keep editing"), style: "cancel", onPress: () => resolve() }, { text: t("Discard"), style: "destructive", onPress: () => void r.load().finally(resolve) }])); };
  return <Screen refreshing={r.loading || Boolean(r.busy)} onRefresh={refresh}><Header title={title} /><ErrorBanner message={r.error} />{r.loading ? <LoadingState /> : null}
    {!r.loading && !r.draft ? <EmptyState title="Settings unavailable" detail="Pull down to try again." /> : children}
    {r.draft && !r.canEdit ? <Text>{t("You can view these settings. Ask the installation owner to change them.")}</Text> : null}
    {r.notice ? <StatusPill label={r.notice} tone="success" /> : null}
    {r.draft ? <AppButton label="Discard changes" variant="ghost" disabled={!r.dirty || Boolean(r.busy)} onPress={() => r.setDraft(r.saved)} /> : null}
  </Screen>;
}

export function SolarSiteScreen() {
  const r = useInstallationSettings(); const { api } = useAuth(); const { t } = useLanguage(); const { colors } = useTheme(); const s = r.draft?.site.solarEstimate;
  const disabled = Boolean(r.busy) || !r.canEdit;
  function field(key: keyof NonNullable<typeof s>, value: string | number | boolean | null) { r.setDraft(current => current && { ...current, site: { ...current.site, solarEstimate: { ...current.site.solarEstimate, [key]: value } } }); }
  function rotateHouse(deltaDegrees: number) {
    if (disabled || !Number.isFinite(deltaDegrees)) return;
    r.setDraft(current => {
      if (!current) return current;
      const solar = current.site.solarEstimate;
      if (!Number.isFinite(solar.roof1Azimuth) || !Number.isFinite(solar.roof2Azimuth)) return current;
      const rotate = (value: number) => (((value + deltaDegrees) % 360) + 360) % 360;
      return { ...current, site: { ...current.site, solarEstimate: { ...solar, roof1Azimuth: rotate(solar.roof1Azimuth), roof2Azimuth: rotate(solar.roof2Azimuth) } } };
    });
  }
  const savedHeading = r.saved?.site.solarEstimate;
  function resetHouseDirection() {
    if (disabled || !savedHeading || !Number.isFinite(savedHeading.roof1Azimuth) || !Number.isFinite(savedHeading.roof2Azimuth)) return;
    const { roof1Azimuth, roof2Azimuth } = savedHeading;
    r.setDraft(current => {
      if (!current) return current;
      const solar = current.site.solarEstimate;
      if (solar.roof1Azimuth === roof1Azimuth && solar.roof2Azimuth === roof2Azimuth) return current;
      return { ...current, site: { ...current.site, solarEstimate: { ...solar, roof1Azimuth, roof2Azimuth } } };
    });
  }
  const numberField = (key: "latitude" | "longitude" | "roof1Kwp" | "roof2Kwp" | "roof1Tilt" | "roof2Tilt" | "roof1Azimuth" | "roof2Azimuth", label: string, unit?: string) => s ? <SettingNumberField key={key} label={label} value={s[key]} onValue={value => field(key, value)} minimum={key === "latitude" ? -90 : key === "longitude" ? -180 : 0} maximum={key === "latitude" ? 90 : key === "longitude" ? 180 : key.includes("Tilt") ? 90 : key.includes("Azimuth") ? 360 : 1000} isBearing={key.includes("Azimuth")} legacyBearing={key.includes("Azimuth") ? r.saved?.site.solarEstimate[key] : undefined} editable={!disabled} unit={unit} /> : null;
  return <InstallationForm title="Solar site" resource={r} invalid={Boolean(s && (settingNumberError(s.latitude, -90, 90) || settingNumberError(s.longitude, -180, 180) || settingNumberError(s.roof1Kwp, 0, 1000) || settingNumberError(s.roof2Kwp, 0, 1000) || s.roof1Kwp + s.roof2Kwp <= 0 || settingNumberError(s.roof1Tilt, 0, 90) || settingNumberError(s.roof2Tilt, 0, 90) || settingBearingError(s.roof1Azimuth, r.saved?.site.solarEstimate.roof1Azimuth) || settingBearingError(s.roof2Azimuth, r.saved?.site.solarEstimate.roof2Azimuth) || settingTimeZoneError(s.timeZoneId) || panelCountError(s.roof1PanelCount) || panelCountError(s.roof2PanelCount) || panelsPerRowError(s.roof1PanelsPerRow, s.roof1PanelCount) || panelsPerRowError(s.roof2PanelsPerRow, s.roof2PanelCount)))}>{s ? <>
    <Card style={{ gap: 14 }}><SectionTitle title="Location" /><TextField label="Site name" value={s.locationLabel} onChangeText={value => field("locationLabel", value)} editable={!disabled} />
      <AppButton label="Use my location" icon={LocateFixed} variant="secondary" disabled={disabled} onPress={() => void r.run("location", async context => {
        const permission = await Location.requestForegroundPermissionsAsync(); if (permission.status !== "granted") throw new Error("Allow location access or enter coordinates manually.");
        const position = await Location.getCurrentPositionAsync({ accuracy: Location.Accuracy.Balanced });
        context.publish(() => r.setDraft(current => current && { ...current, site: { ...current.site, solarEstimate: { ...current.site.solarEstimate, latitude: position.coords.latitude, longitude: position.coords.longitude } } }));
      })} />{numberField("latitude", "Latitude", "°")}{numberField("longitude", "Longitude", "°")}<AppButton label="Test weather here" variant="secondary" disabled={disabled || !Number.isFinite(s.latitude) || !Number.isFinite(s.longitude)} onPress={() => void r.run("weather", async context => { const result = await api.request<{ success: boolean; message: string }>("/api/settings/test/openmeteo", { method: "POST", body: { solarEstimate: { latitude: s.latitude, longitude: s.longitude } }, signal: context.signal }); if (!result.success) throw new Error(result.message); context.publish(() => r.setNotice(result.message)); })} />
      <TextField label="Forecast time zone" value={s.timeZoneId} onChangeText={value => field("timeZoneId", value)} editable={!disabled} helper="Use a time zone such as Europe/Warsaw." error={settingTimeZoneError(s.timeZoneId)} />
      <Text style={{ fontSize: 13, color: colors.ink3 }}>{t("Location is used only when you tap the button. It helps estimate sunlight at your solar site.")}</Text>
    </Card>
    <Card><RoofSunDiagram site={s} directionDisabled={disabled} onOrientationChange={disabled || !Number.isFinite(s.roof1Azimuth) || !Number.isFinite(s.roof2Azimuth) ? undefined : rotateHouse}
      onOrientationReset={savedHeading ? resetHouseDirection : undefined} /></Card>
    {[1, 2].map(array => <Card key={array} style={{ gap: 14 }}><SectionTitle title={t("Solar array {0}", array)} />
      <SettingPanelField value={array === 1 ? s.roof1PanelCount : s.roof2PanelCount} onValue={value => field(array === 1 ? "roof1PanelCount" : "roof2PanelCount", value)} editable={!disabled} />
      <SettingPanelField rows value={array === 1 ? s.roof1PanelsPerRow : s.roof2PanelsPerRow} count={array === 1 ? s.roof1PanelCount : s.roof2PanelCount} onValue={value => field(array === 1 ? "roof1PanelsPerRow" : "roof2PanelsPerRow", value)} editable={!disabled} />
      {numberField(array === 1 ? "roof1Kwp" : "roof2Kwp", "Installed capacity", "kWp")}{numberField(array === 1 ? "roof1Tilt" : "roof2Tilt", "Tilt", "°")}<CompassBearing value={array === 1 ? s.roof1Azimuth : s.roof2Azimuth} onChange={value => field(array === 1 ? "roof1Azimuth" : "roof2Azimuth", value)} disabled={disabled}>{numberField(array === 1 ? "roof1Azimuth" : "roof2Azimuth", "Compass bearing · degrees", "°")}</CompassBearing>
    </Card>)}
    <Card><DataRow label="Total installed capacity" value={Number.isFinite(s.roof1Kwp) && Number.isFinite(s.roof2Kwp) ? `${formatNumber(s.roof1Kwp + s.roof2Kwp, 1)} kWp` : "—"} /><Text style={{ fontSize: 13, color: colors.ink3 }}>{t("Use zero capacity for an unused group. Total capacity must be greater than zero. Bearings: north 0°, east 90°, south 180°, west 270°.")}</Text></Card>
    <Card style={{ gap: 12 }}><SectionTitle title="Primary inverter" />{r.draft?.inverters.length ? r.draft.inverters.map(inverter => <AppButton key={inverter.id} label={inverter.name} variant={r.draft?.primaryInverterId === inverter.id ? "quiet" : "secondary"} disabled={disabled} onPress={() => r.setDraft(current => current && { ...current, primaryInverterId: inverter.id, site: { ...current.site, selectedDeviceSn: inverter.id, solarEstimate: { ...current.site.solarEstimate, deyeSolarPowerIsPvDcConfirmed: false, deyeSolarPowerConfirmedDeviceSn: "" } } })} />) : <Text>{t("Connect an inverter to select a primary source.")}</Text>}
      <SwitchRow title="Confirm DC solar-panel power" subtitle="Confirm only if this inverter reports DC PV power. This enables measured versus expected comparisons." value={s.deyeSolarPowerIsPvDcConfirmed} disabled={disabled || !r.draft?.primaryInverterId} onValueChange={value => r.setDraft(current => current && { ...current, site: { ...current.site, solarEstimate: { ...current.site.solarEstimate, deyeSolarPowerIsPvDcConfirmed: value, deyeSolarPowerConfirmedDeviceSn: value ? current.primaryInverterId ?? "" : "" } } })} />
    </Card></> : null}</InstallationForm>;
}

export function TariffExportScreen() {
  const r = useInstallationSettings(); const { t } = useLanguage(); const { colors } = useTheme(); const sales = r.draft?.site.solarSales;
  const disabled = !r.canEdit || Boolean(r.busy); const source = sales?.priceSource ?? "pse";
  const purchase = r.draft?.site.gridPurchase;
  const invalidPurchase = purchaseRateError(purchase?.monthlyFeePln, purchaseMonthlyMaximum, 2)
    || purchaseRateError(purchase?.pricePlnPerKwh, purchaseUnitMaximum, 6)
    || settingNumberError(purchase?.reportingMonthStartDay ?? 1, 1, 31, true);
  function purchaseField(key: "monthlyFeePln" | "pricePlnPerKwh" | "reportingMonthStartDay", value: number | null) {
    if (disabled) return;
    r.setDraft(current => current && { ...current, site: { ...current.site,
      gridPurchase: { ...current.site.gridPurchase, [key]: value },
    } });
  }
  function field(key: keyof NonNullable<typeof sales>, value: string | boolean | number) { r.setDraft(current => current && { ...current, site: { ...current.site, solarSales: { ...current.site.solarSales, [key]: value } } }); }
  const price = sales?.manualPricePlnPerKwh ?? 0;
  const priceError = source === "manual" && (settingNumberError(price, 0, 1000) || Math.abs(price * 1e6 - Math.round(price * 1e6)) > 0.000001) ? "Choose a valid sale price from 0 to 1000 PLN/kWh or a public HTTPS CSV/XML URL." : null;
  const feedError = source === "feed" && !validPriceFeedUrl(sales?.priceFeedUrl ?? "") ? "Enter a public HTTPS CSV/XML URL." : null;
  return <InstallationForm title="Tariff & export" resource={r} invalid={Boolean(sales && (settingContractDateError(sales.contractStartDate) || settingTimeZoneError(sales.timeZoneId) || priceError || feedError || invalidPurchase))}>{sales ? <><Card style={{ gap: 14 }}>
    <SectionTitle title="Price source" />{([{ value: "pse", label: "PSE RCE" }, { value: "manual", label: "Fixed price" }, { value: "feed", label: "CSV / XML feed" }] as const).map(item => <AppButton key={item.value} label={item.label} variant={source === item.value ? "quiet" : "secondary"} disabled={disabled} onPress={() => field("priceSource", item.value)} />)}
    {source === "manual" ? <><SettingNumberField label="Sale price" unit="PLN/kWh" value={price} onValue={value => field("manualPricePlnPerKwh", value)} minimum={0} maximum={1000} editable={!disabled} />{priceError ? <ErrorBanner message={priceError} /> : null}</> : null}
    {source === "feed" ? <><TextField label="Price feed URL" value={sales.priceFeedUrl ?? ""} onChangeText={value => field("priceFeedUrl", value)} editable={!disabled} keyboardType="url" maxLength={2048} placeholder="https://example.com/prices.csv" error={feedError} /><Text style={{ color: colors.ink3, fontSize: 13 }}>{t("The feed updates automatically. Use interval_start, interval_end and price_pln_per_kwh or price_pln_per_mwh. Timestamps must include Z or a UTC offset.")}</Text></> : null}
    <TextField label="Contract start date" value={sales.contractStartDate} onChangeText={value => field("contractStartDate", value)} editable={!disabled} placeholder="YYYY-MM-DD" helper="Export before this date is excluded from contract totals." error={settingContractDateError(sales.contractStartDate)} />
    <TextField label="Export time zone" value={sales.timeZoneId} onChangeText={value => field("timeZoneId", value)} editable={!disabled} helper="Use a time zone such as Europe/Warsaw." error={settingTimeZoneError(sales.timeZoneId)} />
    {source !== "manual" ? <SwitchRow title="Include negative prices" subtitle="When enabled, negative market prices reduce the estimated export value." value={sales.payNegativePrices} onValueChange={value => field("payNegativePrices", value)} disabled={disabled} /> : null}
  </Card>
    <Card style={{ gap: 14 }}>
      <SectionTitle title="Electricity purchase rates" />
      <SettingNumberField label="Reporting month start day" value={purchase?.reportingMonthStartDay ?? 1}
        minimum={1} maximum={31} integer invalidMessage="Choose a reporting month start day between 1 and 31."
        editable={!disabled} onValue={value => purchaseField("reportingMonthStartDay", value)} />
      <Text style={{ color: colors.ink3, fontSize: 13 }}>{t("The reporting month starts on this day in Production, Export and Balance. Shorter months use their last day.")}</Text>
      <SettingOptionalPurchaseRate label="Monthly fixed fees, gross" unit="PLN" value={purchase?.monthlyFeePln}
        maximum={purchaseMonthlyMaximum} precision={2} editable={!disabled} onValue={value => purchaseField("monthlyFeePln", value)} />
      <SettingOptionalPurchaseRate label="Fixed purchase price per kWh, gross" unit="PLN/kWh" value={purchase?.pricePlnPerKwh}
        maximum={purchaseUnitMaximum} precision={6} editable={!disabled} onValue={value => purchaseField("pricePlnPerKwh", value)} />
      <Text style={{ color: colors.ink3, fontSize: 13 }}>{t("Include usage-based distribution charges in the price per kWh, not in the monthly fees. Leave unknown rates blank.")}</Text>
    </Card>
  </> : null}</InstallationForm>;
}
export function DataRefreshScreen() {
  const r = useInstallationSettings(); const { t } = useLanguage(); const { colors } = useTheme();
  return <InstallationForm title="Data refresh" resource={r} invalid={Boolean(r.draft && settingNumberError(r.draft.polling.intervalSeconds, 1, 3600, true))}>{r.draft ? <Card style={{ gap: 12 }}><Text style={{ color: colors.ink2 }}>{t("How often SmartSolar asks your connected services for readings. Provider limits still apply.")}</Text>{[5, 10, 30, 60, 120, 300].map(seconds => <AppButton key={seconds} label={t("Every {0} seconds", seconds)} variant={r.draft?.polling.intervalSeconds === seconds ? "quiet" : "secondary"} disabled={!r.canEdit || Boolean(r.busy)} onPress={() => r.setDraft(current => current && { ...current, polling: { intervalSeconds: seconds } })} />)}<SettingNumberField label="Custom interval" unit="s" minimum={1} maximum={3600} integer value={r.draft.polling.intervalSeconds} editable={r.canEdit && !r.busy} onValue={value => r.setDraft(current => current && { ...current, polling: { intervalSeconds: value } })} /></Card> : null}</InstallationForm>;
}

export function LanguageScreen() {
  const [error, setError] = useState<string | null>(null); return <Screen><Header title="Language" subtitle="Choose your language for the app and website." /><Group><View style={{ padding: 16 }}><LanguageDropdown onError={setError} /></View></Group><ErrorBanner message={error} /></Screen>;
}
export function AppearanceScreen() {
  const { appearance, setAppearance, colors } = useTheme(); const { t } = useLanguage(); const [error, setError] = useState<string | null>(null);
  return <Screen><Header title="Appearance" /><Group>{(["light", "dark", "system"] as const).map(value => <NavigationRow key={value} title={value === "light" ? "Light" : value === "dark" ? "Dark" : "System"} value={appearance === value ? t("Selected") : undefined} icon={appearance === value ? Check : undefined} onPress={() => void setAppearance(value).catch(e => setError(e.message))} />)}</Group><Text style={{ color: colors.ink3 }}>{t("System follows your device's appearance.")}</Text><ErrorBanner message={error} /></Screen>;
}
export function TimeZoneScreen() {
  const { api, apiBaseUrl, isDemo } = useAuth(); const { t } = useLanguage(); const account = useMemo(() => accountApi(api), [api]);
  const [preference, setPreference] = useState<AccountPreferences | null>(null); const [search, setSearch] = useState(""); const [error, setError] = useState<string | null>(null); const [loading, setLoading] = useState(true);
  const actions = useScopedAction(api, apiBaseUrl, () => { setPreference(null); setLoading(true); setError(null); });
  const load = useCallback(() => actions.run("load", async context => { const value = await account.preferences(context.signal); context.publish(() => { setPreference(value); setLoading(false); }); }, { failed: e => { setError(e instanceof Error ? e.message : "Preferences could not be loaded."); setLoading(false); } }), [account, actions.run]);
  useEffect(() => { void load(); }, [load]);
  const zones = useMemo(() => { const supported = (Intl as unknown as { supportedValuesOf?(key: string): string[] }).supportedValuesOf; return ["UTC", ...(supported ? supported("timeZone") : ["Europe/Warsaw", "Europe/Kyiv", "Europe/London", "America/New_York", "Asia/Tokyo"])]; }, []);
  const choose = (value: string | null) => actions.run("save", async context => { const next = await account.savePreferences(value, context.signal); const fallback = next.displayTimeZoneId ? null : await api.request<{ display: { timeZoneId: string } }>("/api/settings/installation", { signal: context.signal }); context.publish(() => { setPreference(next); setDisplayTimeZone(next.displayTimeZoneId ?? fallback!.display.timeZoneId); }); }, { failed: e => setError(e instanceof Error ? e.message : "Preferences could not be saved.") });
  return <Screen refreshing={loading || Boolean(actions.busy)} onRefresh={load}><Header title="Time zone" subtitle="Your display preference. Solar calculations keep the installation's time zone." /><ErrorBanner message={error} />{loading ? <LoadingState /> : null}<TextField label="Find a time zone" value={search} onChangeText={setSearch} /><Group><NavigationRow title="Use installation time zone" value={preference?.displayTimeZoneId === null ? t("Selected") : undefined} onPress={() => { if (!actions.busy) void choose(null); }} />{zones.filter(zone => zone.toLowerCase().includes(search.toLowerCase())).slice(0, search ? 100 : 30).map(zone => <NavigationRow key={zone} title={zone} value={preference?.displayTimeZoneId === zone ? t("Selected") : undefined} onPress={() => { if (!actions.busy) void choose(zone); }} />)}</Group></Screen>;
}

type ConnectionStatus = { services: { id: string; status: string; socketCount: number; defaultInverterName: string | null; lastReadingAt: string | null; lastConfirmedSwitch: string | null }[]; forecastRetrievedAt: string | null; latestStoredPriceAt: string | null; missingPriceHours: number; settlementTimeZoneId: string; priceSource?: "pse" | "manual" | "feed"; manualPricePlnPerKwh?: number | null };
export function ConnectedServicesScreen() {
  const navigation = useNavigation<Navigation>(); const { api, apiBaseUrl } = useAuth(); const { t } = useLanguage(); const [status, setStatus] = useState<ConnectionStatus | null>(null); const [instances, setInstances] = useState<IntegrationInstance[]>([]); const [providers, setProviders] = useState<IntegrationProvider[]>([]); const [loading, setLoading] = useState(true); const [error, setError] = useState<string | null>(null); const [canEdit, setCanEdit] = useState(false);
  const actions = useScopedAction(api, apiBaseUrl, () => { setStatus(null); setInstances([]); setProviders([]); setLoading(true); setError(null); setCanEdit(false); });
  const load = useCallback(() => actions.run("load", async context => { const [items, catalog, permissions, facts] = await Promise.all([api.integrations.getInstances(context.signal), api.integrations.getCatalog(context.signal), api.accountSecurity.getPermissions(context.signal), api.request<ConnectionStatus>("/api/v2/integrations/status", { signal: context.signal })]); context.publish(() => { setStatus(facts); setInstances(items); setProviders(catalog.providers); setCanEdit(permissions.permissions.includes("ManageIntegrations")); setLoading(false); }); }, { failed: e => { setError(e instanceof Error ? e.message : "Connections could not be loaded."); setLoading(false); } }), [api, actions.run]);
  useEffect(() => { void load(); }, [load]);
  function connect(instanceId?: string) { navigation.navigate("Connect", { instanceId }); }
  function setEnabled(instance: IntegrationInstance, enabled: boolean) { return actions.run("connection", async context => { const next = await api.integrations.setEnabled(instance.id, enabled, { expectedRevision: instance.revision, packageVersion: instance.packageVersion, packageDigest: instance.packageDigest, descriptorDigest: instance.descriptorDigest }, context.signal); context.publish(() => setInstances(items => items.map(item => item.id === next.id ? next : item))); }, { failed: e => setError(e instanceof Error ? e.message : "Connection could not be changed.") }); }
  return <Screen refreshing={loading || Boolean(actions.busy)} onRefresh={load}><Header title="Connected services" /><ErrorBanner message={error} />{loading ? <LoadingState /> : !instances.length ? <EmptyState title="No connected services" detail="Connect your inverter or smart plugs to start collecting readings." /> : instances.map(instance => <Card key={instance.id} style={{ gap: 12 }}><SectionTitle title={instance.name} /><StatusPill label={status?.services.find(service => service.id === instance.id)?.status === "connected" ? "Connected" : status?.services.find(service => service.id === instance.id)?.status === "needs_attention" ? "Needs attention" : instance.status === "enabled" ? "Enabled" : "Disabled"} tone={instance.status === "enabled" ? "success" : "neutral"} /><Text>{providers.find(item => item.providerId === instance.providerId)?.displayName ?? instance.providerId}</Text><DataRow label="Package version" value={instance.packageVersion} />{status?.services.filter(service => service.id === instance.id).map(service => <View key={service.id}><DataRow label="Smart plugs" value={String(service.socketCount)} /><DataRow label="Primary inverter" value={service.defaultInverterName ?? t("None")} /><DataRow label="Last reading" value={service.lastReadingAt ? formatDateTime(service.lastReadingAt) : t("Unknown")} /><DataRow label="Last confirmed switch" value={service.lastConfirmedSwitch ? formatDateTime(service.lastConfirmedSwitch) : t("Unknown")} /></View>)}<AppButton label="Edit connection" variant="secondary" disabled={!canEdit || Boolean(actions.busy)} onPress={() => connect(instance.id)} /><AppButton label={instance.status === "enabled" ? "Disable connection" : "Enable connection"} variant={instance.status === "enabled" ? "critical" : "secondary"} disabled={!canEdit || Boolean(actions.busy)} onPress={() => { if (instance.status !== "enabled") void setEnabled(instance, true); else Alert.alert(t("Disable connection?"), t("Its devices will stop receiving new readings until you enable it again."), [{ text: t("Cancel"), style: "cancel" }, { text: t("Disable"), style: "destructive", onPress: () => void setEnabled(instance, false) }]); }} /></Card>)}{status ? <><Card><SectionTitle title="Weather forecast" /><DataRow label="Forecast updated" value={status.forecastRetrievedAt ? formatDateTime(status.forecastRetrievedAt) : t("Unknown")} /></Card><Card><SectionTitle title="Electricity prices" /><DataRow label="Price source" value={status.priceSource === "manual" ? t("Fixed price") : status.priceSource === "feed" ? t("CSV / XML feed") : "PSE RCE"} />{status.priceSource === "manual" ? <DataRow label="Sale price" value={`${formatNumber(status.manualPricePlnPerKwh ?? 0, 6)} PLN/kWh`} /> : <><DataRow label="Latest stored interval" value={status.latestStoredPriceAt ? formatDateTime(status.latestStoredPriceAt) : t("Unknown")} /><DataRow label="Missing price hours today" value={String(status.missingPriceHours)} /></>}<DataRow label="Settlement time zone" value={status.settlementTimeZoneId} /></Card></> : null}<AppButton label="Connect a service" icon={Plug} disabled={!canEdit || Boolean(actions.busy)} onPress={() => connect()} /></Screen>;
}

function useAccountResource<T>(read: (signal: AbortSignal) => Promise<T>, initial: T) {
  const { api, apiBaseUrl, isDemo } = useAuth(); const [value, setValue] = useState(initial); const [loading, setLoading] = useState(true); const [error, setError] = useState<string | null>(null); const [notice, setNotice] = useState<string | null>(null);
  const actions = useScopedAction(api, apiBaseUrl, () => { setValue(initial); setLoading(true); setError(null); setNotice(null); });
  const load = useCallback(() => actions.run("load", async context => { if (isDemo) { context.publish(() => setLoading(false)); return; } const result = await read(context.signal); context.publish(() => { setValue(result); setLoading(false); }); }, { failed: e => { setError(e instanceof Error ? e.message : "Account could not be loaded."); setLoading(false); } }), [read, actions.run, isDemo]);
  useEffect(() => { void load(); }, [load]);
  const run = (label: string, action: Parameters<typeof actions.run>[1]) => actions.run(label, action, { started: () => { setError(null); setNotice(null); }, failed: e => setError(e instanceof Error ? e.message : "Account action failed.") });
  return { value, setValue, loading, load, error, notice, setNotice, run, busy: actions.busy, isDemo };
}
function useProof() { const { api, apiBaseUrl } = useAuth(); const [value, setValue] = useState<{ api: typeof api; baseUrl: string; proof: AccountSecurityProof | null } | null>(null); const [revision, setRevision] = useState(0); const setProof = useCallback((proof: AccountSecurityProof | null) => setValue({ api, baseUrl: apiBaseUrl, proof }), [api, apiBaseUrl]); return { proof: value?.api === api && value.baseUrl === apiBaseUrl ? value.proof : null, setProof, revision, clear: () => { setProof(null); setRevision(value => value + 1); } }; }
function ProofCard({ proof, operation, busy }: { proof: ReturnType<typeof useProof>; operation: string; busy: boolean }) { return <Card><AccountProofForm operation={operation} onProof={proof.setProof} disabled={busy} revision={proof.revision} /></Card>; }
function AccountNotice({ message }: { message: string | null }) { return message ? <StatusPill label={message} tone="success" /> : null; }
function useExportZip() {
  const { api } = useAuth();
  return async (proof: AccountSecurityProof, signal: AbortSignal, isCurrent: () => boolean) => {
    const bytes = await api.exportZip(proof, signal); if (!isCurrent()) return;
    if (!await Sharing.isAvailableAsync()) throw new Error("File sharing is unavailable on this device.");
    const file = new File(Paths.cache, `SmartSolar-export-${Date.now()}.zip`);
    try { file.write(bytes); if (isCurrent()) await Sharing.shareAsync(file.uri, { mimeType: "application/zip", UTI: "public.zip-archive", dialogTitle: "Export account data" }); }
    finally { if (file.exists) file.delete(); }
  };
}

export function SignInSecurityScreen() {
  const navigation = useNavigation<Navigation>(); const { api, apiBaseUrl, logout } = useAuth(); const { t } = useLanguage(); const { colors } = useTheme(); const account = useMemo(() => accountApi(api), [api]);
  const read = useCallback((signal: AbortSignal) => account.methods(signal), [account]); const r = useAccountResource<AccountMethods | null>(read, null);
  const [provider, setProvider] = useState<"Apple" | "Google">("Google"); const [operation, setOperation] = useState("identity-unlink"); const proof = useProof(); const exportZip = useExportZip(); const busy = Boolean(r.busy);
  useEffect(() => { if (r.value) { setProvider(r.value.googleLinked || !r.value.appleLinked ? "Google" : "Apple"); setOperation(r.value.googleLinked || r.value.appleLinked ? "identity-unlink" : "identity-link"); proof.clear(); } }, [r.value]);
  function select(next: "Apple" | "Google", action: string) { setProvider(next); setOperation(action); proof.clear(); }
  function unlink() { if (!proof.proof) return; const captured = proof.proof; Alert.alert(t("Remove sign-in method?"), t("You will need another linked method to sign in. Your installation and trial are kept."), [{ text: t("Cancel"), style: "cancel" }, { text: t("Remove"), style: "destructive", onPress: () => void r.run("unlink", async context => { try { const value = await account.unlink(provider, captured, context.signal); context.publish(() => { r.setValue(value); r.setNotice("Sign-in method removed"); }); } finally { context.publish(proof.clear); } }) }]); }
  const link = () => { if (!proof.proof) return; const captured = proof.proof; return r.run("link", async context => { try {
    if (provider === "Apple") { const flow = await account.startAppleLink(captured, context.signal); if (!context.isCurrent()) return; const identity = await appleIdentity(flow.rawNonce); if (!identity || !context.isCurrent()) return; const value = await account.finishAppleLink(flow.flowId, identity, context.signal); context.publish(() => r.setValue(value)); }
    else { const result = await googleSignIn(apiBaseUrl, (challenge, state) => api.request("/api/auth/google/link/start", { method: "POST", body: { codeChallenge: challenge, state, proof: captured }, signal: context.signal, skipUnauthorizedHandler: true })); if (!result || !context.isCurrent()) return; await api.exchangeGoogleCode(result.code, result.codeVerifier, context.signal); const value = await account.methods(context.signal); context.publish(() => r.setValue(value)); }
    context.publish(() => r.setNotice("Sign-in method linked"));
  } finally { context.publish(proof.clear); } }); };
  return <Screen refreshing={r.loading || busy} onRefresh={r.load}><Header title="Sign-in & security" /><ErrorBanner message={r.error} /><AccountNotice message={r.notice} />{r.loading ? <LoadingState /> : null}
    <Group><NavigationRow title="Email" value={r.value?.email ?? t("Not linked")} subtitle={r.value?.email ? "Verified" : undefined} onPress={() => navigation.navigate("EditProfile")} /><NavigationRow title="Phone" value={r.value?.phone ?? t("Not linked")} subtitle={r.value?.phone ? "Verified" : undefined} onPress={() => navigation.navigate("EditProfile")} />
      {(["Google", "Apple"] as const).map(item => <NavigationRow key={item} title={item} value={t((item === "Apple" ? r.value?.appleLinked : r.value?.googleLinked) ? "Linked" : "Not linked")} onPress={() => { if (!busy) select(item, (item === "Apple" ? r.value?.appleLinked : r.value?.googleLinked) ? "identity-unlink" : "identity-link"); }} />)}</Group>
    <Text style={{ fontSize: 13, color: colors.ink3 }}>{t("Linked methods sign in to the same account. At least one usable method must remain.")}</Text>
    {operation !== "export" ? <Card style={{ gap: 12 }}><SectionTitle title={t(operation === "identity-link" ? "Link {0}" : "Remove {0}", provider)} /><AccountProofForm operation={operation} onProof={proof.setProof} disabled={busy} revision={proof.revision} /><AppButton label={operation === "identity-link" ? "Link sign-in method" : "Remove sign-in method"} variant={operation === "identity-link" ? "primary" : "critical"} disabled={!proof.proof || busy || r.isDemo} onPress={() => operation === "identity-link" ? void link() : unlink()} /></Card> : null}
    <Group><NavigationRow title="Password & sessions" onPress={() => navigation.navigate("PasswordSessions")} /><NavigationRow title="Export account data" subtitle="Download your account and installation data as a ZIP file." onPress={() => { if (!busy) { setOperation("export"); proof.clear(); } }} /><NavigationRow title="Delete account" critical onPress={() => navigation.navigate("DeleteAccount")} /></Group>
    {operation === "export" ? <Card style={{ gap: 12 }}><SectionTitle title="Export account data" /><AccountProofForm operation="export" onProof={proof.setProof} disabled={busy} revision={proof.revision} /><AppButton label="Export ZIP" disabled={!proof.proof || busy || r.isDemo} loading={r.busy === "export"} onPress={() => { if (proof.proof) void r.run("export", async context => { try { await exportZip(proof.proof!, context.signal, context.isCurrent); context.publish(() => r.setNotice("Export ready")); } finally { context.publish(proof.clear); } }); }} /></Card> : null}
    {!r.isDemo ? <AppButton label="Sign out" variant="critical" onPress={() => void logout()} /> : null}
  </Screen>;
}

export function PasswordSessionsScreen() {
  const navigation = useNavigation<Navigation>(); const { api, logout } = useAuth(); const { t } = useLanguage(); const account = useMemo(() => accountApi(api), [api]); const read = useCallback(async (signal: AbortSignal) => (await account.sessions(signal)).sessions, [account]); const r = useAccountResource<AccountSession[]>(read, []); const proof = useProof(); const busy = Boolean(r.busy);
  function revoke(session?: AccountSession) { if (!proof.proof) return; const captured = proof.proof; Alert.alert(t(session ? "Sign out this device?" : "Sign out other devices?"), t("Those sessions will need to sign in again."), [{ text: t("Cancel"), style: "cancel" }, { text: t("Sign out"), style: "destructive", onPress: () => void r.run("revoke", async context => { try { if (session) await account.revokeSession(session.id, captured, context.signal); else await account.revokeOthers(captured, context.signal); if (session?.isCurrent) { if (context.isCurrent()) await logout(); return; } const next = (await account.sessions(context.signal)).sessions; context.publish(() => { r.setValue(next); r.setNotice("Sessions ended"); }); } finally { context.publish(proof.clear); } }) }]); }
  return <Screen refreshing={r.loading || busy} onRefresh={r.load}><Header title="Password & sessions" /><ErrorBanner message={r.error} /><AccountNotice message={r.notice} /><Group><NavigationRow title="Change password" onPress={() => navigation.navigate("ChangePassword")} /></Group><SectionTitle title="Signed-in devices" />{r.loading ? <LoadingState /> : r.value.length ? r.value.map(session => <Card key={session.id} style={{ gap: 12 }}><SectionTitle title={session.client ?? session.platform ?? t("Device details unavailable")} trailing={session.isCurrent ? <StatusPill label="This device" tone="info" /> : undefined} /><DataRow label="Signed in" value={formatDateTime(session.createdAt)} /><DataRow label="Last active" value={session.lastSeenAt ? formatDateTime(session.lastSeenAt) : t("Unknown")} /><AppButton label="Sign out this device" variant="critical" disabled={!proof.proof || busy} onPress={() => revoke(session)} /></Card>) : <EmptyState title={r.isDemo ? "Sample account" : "No mobile sessions"} detail="Browser sessions are controlled by signing out or changing your password." />}
    <ProofCard proof={proof} operation="sessions" busy={busy} /><AppButton label="Sign out other devices" variant="critical" disabled={!proof.proof || busy || r.isDemo || !r.value.some(session => !session.isCurrent)} onPress={() => revoke()} /></Screen>;
}

export function ChangePasswordScreen() {
  const { api, apiBaseUrl, logout, isDemo } = useAuth(); const { colors } = useTheme(); const { t } = useLanguage(); const [password, setPassword] = useState(""); const [confirm, setConfirm] = useState(""); const [error, setError] = useState<string | null>(null); const proof = useProof(); const actions = useScopedAction(api, apiBaseUrl, () => { setPassword(""); setConfirm(""); setError(null); proof.clear(); }); const dirty = Boolean(password || confirm); useDiscardGuard(dirty);
  const valid = password.length >= 12 && password.length <= 128 && password === confirm;
  return <Screen><Header title="Change password" /><Text style={{ color: colors.ink2 }}>{t("Use at least 12 characters. Changing the password signs out all devices, including this one.")}</Text><ErrorBanner message={error} /><ProofCard proof={proof} operation="password" busy={Boolean(actions.busy)} /><TextField label="New password" value={password} onChangeText={setPassword} secureTextEntry autoComplete="new-password" maxLength={128} editable={!actions.busy} /><TextField label="Confirm new password" value={confirm} onChangeText={setConfirm} secureTextEntry autoComplete="new-password" maxLength={128} editable={!actions.busy} error={confirm && password !== confirm ? "Passwords do not match." : null} /><AppButton label="Change password" disabled={!valid || !proof.proof || Boolean(actions.busy) || isDemo} loading={Boolean(actions.busy)} onPress={() => void actions.run("password", async context => { try { await api.request("/api/auth/security/password", { method: "POST", body: { proof: proof.proof, newPassword: password }, signal: context.signal, skipUnauthorizedHandler: true }); if (context.isCurrent()) { setPassword(""); setConfirm(""); await logout(); } } finally { context.publish(proof.clear); } }, { failed: e => setError(e instanceof Error ? e.message : t("Password could not be changed.")) })} /></Screen>;
}
export function DeleteAccountScreen() {
  const { api, apiBaseUrl, logout, isDemo } = useAuth(); const { colors } = useTheme(); const { t } = useLanguage(); const [confirmation, setConfirmation] = useState(""); const [error, setError] = useState<string | null>(null); const proof = useProof(); const actions = useScopedAction(api, apiBaseUrl, () => { setConfirmation(""); setError(null); proof.clear(); });
  function remove() { Alert.alert(t("Delete account permanently?"), t("This cannot be undone. Your owned installations, rules and saved readings will be removed."), [{ text: t("Cancel"), style: "cancel" }, { text: t("Delete account"), style: "destructive", onPress: () => void actions.run("delete", async context => { try { await api.request("/api/auth/security/delete", { method: "POST", body: proof.proof, signal: context.signal, skipUnauthorizedHandler: true }); if (context.isCurrent()) await logout(); } finally { context.publish(proof.clear); } }, { failed: e => setError(e instanceof Error ? e.message : "Account could not be deleted.") }) }]); }
  return <Screen><Header title="Delete account" /><Card style={{ gap: 12 }}><Text style={{ color: colors.criticalText }}>{t("This permanently removes your account and owned installation data, including rules, activity and readings.")}</Text><Text style={{ color: colors.ink2 }}>{t("An App Store subscription must be canceled separately in your Apple Account. Export your data first if you want to keep it.")}</Text></Card><ErrorBanner message={error} /><ProofCard proof={proof} operation="delete" busy={Boolean(actions.busy)} /><TextField label="Type DELETE to confirm" value={confirmation} onChangeText={setConfirmation} editable={!actions.busy} /><AppButton label="Delete account" variant="critical" loading={Boolean(actions.busy)} disabled={confirmation !== "DELETE" || !proof.proof || Boolean(actions.busy) || isDemo} onPress={remove} /></Screen>;
}

export function EditProfileScreen() {
  const { api } = useAuth(); const { t } = useLanguage(); const { colors } = useTheme(); const account = useMemo(() => accountApi(api), [api]); const read = useCallback((signal: AbortSignal) => account.profile(signal), [account]); const r = useAccountResource<AccountProfile | null>(read, null); const [name, setName] = useState(""); const [channel, setChannel] = useState<VerificationChannel>("email"); const [destination, setDestination] = useState(""); const [challenge, setChallenge] = useState<{ challengeId: string; expiresAt: string; retryAt: number } | null>(null); const [code, setCode] = useState(""); const [now, setNow] = useState(Date.now()); const proof = useProof(); const busy = Boolean(r.busy);
  useEffect(() => { setName(r.value?.displayName ?? ""); setDestination(""); setChallenge(null); setCode(""); proof.clear(); }, [r.value]);
  useEffect(() => { const timer = setInterval(() => setNow(Date.now()), 1000); return () => clearInterval(timer); }, []); useDiscardGuard(name !== (r.value?.displayName ?? "") || Boolean(destination || challenge));
  const start = () => { if (!proof.proof) return; return r.run("contact", async context => { try { const next = await account.startContact(channel, destination.trim(), proof.proof!, context.signal); context.publish(() => { setChallenge({ ...next, retryAt: Date.now() + next.retryAfterSeconds * 1000 }); setCode(""); }); } finally { context.publish(proof.clear); } }); };
  return <Screen refreshing={r.loading || busy} onRefresh={r.load}><Header title="Your profile" /><ErrorBanner message={r.error} /><AccountNotice message={r.notice} />{r.loading ? <LoadingState /> : null}<Card style={{ gap: 12 }}><TextField label="Display name" value={name} onChangeText={setName} editable={!busy && !r.isDemo} maxLength={100} /><AppButton label="Save name" disabled={busy || r.isDemo || name.trim() === (r.value?.displayName ?? "")} loading={r.busy === "name"} onPress={() => void r.run("name", async context => { const next = await account.saveProfile(name, context.signal); context.publish(() => { r.setValue(next); r.setNotice("Profile saved"); }); })} /></Card>
    <Card style={{ gap: 12 }}><SectionTitle title="Verified contacts" /><DataRow label="Email" value={r.value?.verifiedEmail ?? t("Not linked")} /><DataRow label="Phone" value={r.value?.verifiedPhone ?? t("Not linked")} /><Text style={{ color: colors.ink3, fontSize: 13 }}>{t("Your current contact stays linked until the replacement is verified. Existing accounts cannot be merged.")}</Text><SegmentedControl options={[{ label: "Email", value: "email" }, { label: "Phone", value: "phone" }]} value={channel} onChange={value => { if (!busy) { setChannel(value); setDestination(""); setChallenge(null); setCode(""); proof.clear(); } }} /><TextField label={channel === "email" ? "New email" : "New phone"} value={destination} onChangeText={value => { setDestination(value); setChallenge(null); setCode(""); }} keyboardType={channel === "email" ? "email-address" : "phone-pad"} autoComplete={channel === "email" ? "email" : "tel"} editable={!busy && !r.isDemo} />
      <AccountProofForm operation="contact-change" onProof={proof.setProof} disabled={busy} revision={proof.revision} /><AppButton label={challenge && challenge.retryAt > now ? t("Resend in {0}s", Math.ceil((challenge.retryAt - now) / 1000)) : "Verify new contact"} variant="secondary" disabled={!proof.proof || !destination.trim() || busy || r.isDemo || Boolean(challenge && challenge.retryAt > now)} onPress={() => void start()} />
      {challenge ? <><TextField label="Verification code" value={code} onChangeText={value => setCode(value.replace(/\D/g, "").slice(0, 6))} keyboardType="number-pad" autoComplete="one-time-code" textContentType="oneTimeCode" maxLength={6} editable={!busy} />{now >= Date.parse(challenge.expiresAt) ? <ErrorBanner message="The code expired. Request another code." /> : null}<AppButton label="Confirm new contact" disabled={code.length !== 6 || busy || now >= Date.parse(challenge.expiresAt)} onPress={() => void r.run("confirm", async context => { const next = await account.completeContact(challenge.challengeId, code, context.signal); context.publish(() => { r.setValue(next); r.setNotice("Contact verified"); }); })} /></> : null}
    </Card></Screen>;
}
export function ServerSettingsScreen() {
  const { apiBaseUrl, updateApiBaseUrl, isDemo } = useAuth(); const { t } = useLanguage(); const [value, setValue] = useState(apiBaseUrl); const [error, setError] = useState<string | null>(null); const [busy, setBusy] = useState(false); useDiscardGuard(value !== apiBaseUrl);
  async function save() { if (busy) return; setBusy(true); setError(null); try { await updateApiBaseUrl(value); } catch (e) { setError(e instanceof Error ? e.message : "Server could not be saved."); } finally { setBusy(false); } }
  return <Screen><Header title="Server" subtitle="Advanced connection setting" /><Text>{t("Changing the server signs you out. Use only a server you trust.")}</Text><ErrorBanner message={error} /><TextField label="Server URL" value={value} onChangeText={setValue} keyboardType="url" editable={!busy && !isDemo} /><AppButton label="Save server" disabled={busy || isDemo || value === apiBaseUrl} loading={busy} onPress={() => Alert.alert(t("Change server?"), t("You will need to sign in to the new server."), [{ text: t("Cancel"), style: "cancel" }, { text: t("Continue"), onPress: () => void save() }])} />{isDemo ? <Text>{t("Exit demo before changing the server address.")}</Text> : null}</Screen>;
}
