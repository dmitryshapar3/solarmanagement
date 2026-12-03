import { useCallback, useEffect, useMemo, useState } from "react";
import { View } from "react-native";
import { useNavigation } from "@react-navigation/native";
import type { NativeStackNavigationProp } from "@react-navigation/native-stack";
import { Info, Table2 } from "lucide-react-native";
import { useAuth } from "../../application/AuthContext";
import { useLanguage } from "../../application/LanguageContext";
import type { RootStackParamList } from "../../application/navigationTypes";
import type { EnergyBalanceResponse } from "../../core/api/redesignTypes";
import { AppButton, Banner, Card, DataRow, ErrorBanner, LoadingState, SectionTitle, SegmentedControl, ThemedText as Text } from "../../core/components";
import { ExportChart } from "../../ui/charts/ExportChart";
import { useTheme } from "../../ui/theme/ThemeProvider";
import { amount, momentCaption, tickCaption, zonedDate, type ChartPoint } from "./chartPolicy";
import { energyRequestRange, energySelectionKey, energyWindow, salesPeriod, type EnergySelection } from "./energySelection";
import { useFocusedResource } from "./useFocusedResource";
import { useEnergyCsv } from "./useEnergyCsv";

type BalanceMetric = "energy" | "value";
export function balancePoints(data: EnergyBalanceResponse, metric: BalanceMetric, daily: boolean,
    t: (phrase: string, ...values: unknown[]) => string): ChartPoint[] {
  const { timeZoneId } = data.sales;
  const period = daily ? "Day" : "Month";
  const unit = metric === "energy" ? "kWh" : "PLN";
  return data.buckets.map(bucket => {
    const value = bucket.expectedHours === 0 ? null
      : metric === "energy" ? bucket.purchasedKwh : bucket.netPln ?? bucket.knownNetPln;
    const label = momentCaption(bucket.start, timeZoneId);
    return { timestamp: bucket.start, label: tickCaption(bucket.start, timeZoneId, period),
      completed: value, partial: bucket.isPartial,
      description: [label, amount(value, unit), bucket.expectedHours === 0 && bucket.fixedFeesPln == null ? t("Upcoming")
        : bucket.expectedHours === 0 ? `${t("Fixed fees")}: ${amount(bucket.fixedFeesPln, "PLN")}`
        : bucket.isPartial ? t("Covered hours only") : t("Completed hours only")].join(" · ") };
  });
}

export function BalanceView({ selection, onTodayResolved }: { selection: EnergySelection; onTodayResolved: (today: string) => void }) {
  const { api } = useAuth(); const { colors } = useTheme(); const { t } = useLanguage();
  const navigation = useNavigation<NativeStackNavigationProp<RootStackParamList>>();
  const { date, from, through } = selection;
  const period = salesPeriod(selection.period);
  const key = energySelectionKey(selection);
  const [metric, setMetric] = useState<BalanceMetric>("energy");
  const [how, setHow] = useState(false);
  const [table, setTable] = useState<{ key: string; limit: number } | null>(null);
  const resource = useFocusedResource(`balance:${key}`, useCallback(async (signal: AbortSignal) => {
    const selected = date ?? zonedDate(new Date(), (await api.getSiteSettings(signal)).solarSales.timeZoneId);
    return api.balance({ period, date: selected, ...energyRequestRange(selection, selected), includeUpcoming: true }, signal);
  }, [api, period, date, from, through, key]), api);
  const report = useEnergyCsv("energy-balance",key);
  const data = resource.data;
  useEffect(() => { if (data?.sales.today) onTodayResolved(data.sales.today); }, [data?.sales.today, onTodayResolved]);
  const points = useMemo(() => data ? balancePoints(data, metric, period === "Day", t) : [], [data, metric, period, t]);
  if (!data) return <><ErrorBanner message={resource.error ?? report.error} />{resource.loading ? <LoadingState /> : null}</>;
  const { total, sales } = data;
  const net = total.netPln ?? total.knownNetPln;
  const showTable = table?.key === key;
  return <>
    <ErrorBanner message={resource.error ?? report.error} />
    <View style={{ gap: 8 }}><View style={{ flexDirection: "row", gap: 8 }}>
      <BalanceStat label="Purchased from grid" value={amount(total.purchasedKwh, "kWh")} detail={`${t("Purchase cost")}: ${amount(total.purchasePln, "PLN")}`} />
      <BalanceStat label="Fixed fees" value={amount(total.fixedFeesPln, "PLN")} />
    </View><View style={{ flexDirection: "row", gap: 8 }}>
      <BalanceStat label="Estimated deposit" value={amount(total.exportCreditPln, "PLN")} />
      <BalanceStat label="Estimated net cost" value={amount(net, "PLN")} detail={t(total.isPartial ? "Covered hours only" : "Completed hours only")} />
    </View></View>
    {!data.configured ? <Banner><View style={{ gap: 8 }}>
      <Text style={{ color: colors.ink2 }}>{t("Add purchase rates to estimate your net cost.")}</Text>
      <AppButton label="Electricity purchase rates" variant="secondary" compact onPress={() => navigation.navigate("MainTabs", { screen: "HomeTab", params: { screen: "TariffExport" } })} />
    </View></Banner> : null}
    <Card style={{ padding: 16, gap: 12 }}>
      <SegmentedControl options={[{ label: "kWh", value: "energy" }, { label: "PLN", value: "value" }]} value={metric} onChange={setMetric} />
      <ExportChart key={`${key}:${metric}`} points={points} unit={metric === "energy" ? "kWh" : "PLN"}
        accessibilityLabel={t(metric === "energy" ? "Purchased from grid" : "Estimated net cost")} />
      <View style={{ flexDirection: "row", flexWrap: "wrap", gap: 8 }}>
        <View style={{ flex: 1, minWidth: 120 }}><AppButton label="Details" variant="quiet" icon={Table2} compact
          onPress={() => setTable(showTable ? null : { key, limit: 48 })} /></View>
        <View style={{ flex: 1, minWidth: 120 }}><AppButton label="How settlement works" variant="quiet" icon={Info} compact
          onPress={() => setHow(value => !value)} /></View>
      </View>
    </Card>
    <AppButton label="Download CSV" variant="secondary" compact loading={report.sharing}
      onPress={() => void report.share(signal => api.balanceCsv({ period, date: period === "Month" ? energyWindow(selection, sales.today).date : date ?? sales.today, ...energyRequestRange(selection, sales.today), includeUpcoming: true }, signal))} />
    {showTable ? <Card style={{ gap: 10 }}>
      <SectionTitle title="Details" />
      {[...data.buckets].reverse().slice(0, table.limit).map(bucket => <View key={bucket.start} style={{ gap: 4, paddingVertical: 8, borderBottomWidth: 1, borderBottomColor: colors.line }}>
        <DataRow label={momentCaption(bucket.start, sales.timeZoneId)} value={amount(bucket.netPln ?? bucket.knownNetPln, "PLN")} />
                <Text style={{ color: colors.ink2, fontSize: 13 }}>{amount(bucket.purchasedKwh, "kWh")} · {bucket.expectedHours === 0 && bucket.fixedFeesPln == null ? t("Upcoming") : `${bucket.valuedHours} / ${bucket.expectedHours} h`}</Text>
        {(bucket.expectedHours > 0 || bucket.fixedFeesPln != null) ? <Text style={{ color: colors.ink2, fontSize: 13 }}>
          {t("Purchase cost")}: {amount(bucket.purchasePln, "PLN")} · {t("Fixed fees")}: {amount(bucket.fixedFeesPln, "PLN")} · {t("Estimated deposit")}: {amount(bucket.exportCreditPln, "PLN")}
        </Text> : null}
      </View>)}
      {data.buckets.length > table.limit ? <AppButton label="Previous period" variant="quiet" onPress={() => setTable({ key, limit: table.limit + 48 })} /> : null}
    </Card> : null}
    <Card style={{ gap: 8 }}>
      <SectionTitle title="Data coverage" />
      <DataRow label="Gross grid import" value={amount(total.grossImportKwh, "kWh")} />
      <DataRow label="Measured hours" value={`${total.measuredHours} / ${total.expectedHours}`} />
      <DataRow label="Hours valued" value={`${total.valuedHours} / ${total.expectedHours}`} />
      {total.isPartial ? <Text style={{ color: colors.warningText, fontSize: 13 }}>{t("The partial balance includes all accrued fixed fees and only energy hours with readings and a known export value.")}</Text> : null}
      <ErrorBanner message={sales.dataError} /><ErrorBanner message={sales.priceError} />
      <Text style={{ color: colors.ink3, fontSize: 13 }}>{t("Settlement time zone: {0}", sales.timeZoneId)}</Text>
      {sales.updatedAt ? <Text style={{ color: colors.ink3, fontSize: 13 }}>{t("Updated {0}", momentCaption(sales.updatedAt, sales.timeZoneId))}</Text> : null}
    </Card>
    {how ? <Card style={{ gap: 8 }}>
      <Text style={{ color: colors.ink2 }}>{t("Purchase cost uses hourly net imports after the export contract starts. The monthly fixed fee is split equally across calendar days, and the full daily share is booked at local midnight.")}</Text>
      <Text style={{ color: colors.ink2 }}>{t("This is an inverter-based estimate, not the amount due. The supplier applies the prosumer deposit to eligible energy charges, not distribution or fixed fees.")}</Text>
    </Card> : null}
  </>;
}
function BalanceStat({ label, value, detail }: { label: string; value: string; detail?: string }) {
  const { colors } = useTheme(); const { t } = useLanguage();
  return <Card style={{ flex: 1, padding: 14, gap: 4 }}>
    <Text style={{ color: colors.ink2, fontSize: 13 }}>{t(label)}</Text>
    <Text adjustsFontSizeToFit numberOfLines={1} style={{ fontSize: 22, lineHeight: 27, fontWeight: "700" }}>{value}</Text>
    {detail ? <Text style={{ color: colors.ink2, fontSize: 12 }}>{detail}</Text> : null}
  </Card>;
}
