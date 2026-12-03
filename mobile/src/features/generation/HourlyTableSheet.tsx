import { useCallback, useState } from "react";
import { useRoute, type RouteProp } from "@react-navigation/native";
import { View } from "react-native";
import { useAuth } from "../../application/AuthContext";
import { useLanguage } from "../../application/LanguageContext";
import type { RootStackParamList } from "../../application/navigationTypes";
import { AppButton, Screen, Header, Card, ErrorBanner, LoadingState, ThemedText as Text } from "../../core/components";
import { useTheme } from "../../ui/theme/ThemeProvider";
import { amount, momentCaption } from "../energy/chartPolicy";
import { useFocusedResource } from "../energy/useFocusedResource";
import { MiniRangeBar } from "../../ui/charts/MiniRangeBar";
import { productionStatus, WeatherAttribution } from "./ProductionView";

const pageSize = 72;
export function HourlyTableSheet() {
  const { api } = useAuth(); const { t } = useLanguage(); const { colors } = useTheme();
  const route = useRoute<RouteProp<RootStackParamList, "ProductionHourlySheet">>();
  const { period = "Today", date, from, through, selectedTimestamp } = route.params ?? {};
  const key = `${period}:${date ?? "today"}:${from ?? ""}:${through ?? ""}:${selectedTimestamp ?? ""}`;
  const r = useFocusedResource(`hourly-production:${key}`, useCallback((signal: AbortSignal) =>
    api.getProduction(period, date, signal, from && through ? { from, through } : undefined), [api, period, date, from, through]), api);
  const [offset, setOffset] = useState<{ key: string; page: number } | null>(null);
  const data = r.data;
  const hours = data?.hours ?? [];
  const selectedAt = selectedTimestamp ? Date.parse(selectedTimestamp) : null;
  const focus = selectedAt === null || !Number.isFinite(selectedAt) ? 0
    : Math.max(0, hours.findIndex(hour => Date.parse(hour.timestamp) >= selectedAt));
  const page = offset?.key === key ? Math.min(offset.page, Math.max(0, Math.ceil(hours.length / pageSize) - 1))
    : Math.floor(focus / pageSize);
  const start = page * pageSize;
  const visible = hours.slice(start, start + pageSize);
  const maximum = visible.reduce((max, hour) => Math.max(max, hour.actualKw ?? 0, hour.upperKw ?? 0), 1);

  return <Screen refreshing={r.loading} onRefresh={() => r.refresh()}>
    <Header title="Hourly table" subtitle="Hourly average power · kW" />
    <ErrorBanner message={r.error} />
    {r.loading && !data ? <LoadingState /> : null}
    {data ? <>
      <ErrorBanner message={data.actualError} /><ErrorBanner message={data.weatherError} />
      {hours.length > pageSize ? <View style={{ flexDirection: "row", flexWrap: "wrap", gap: 8 }}>
        <AppButton label="Previous period" variant="secondary" compact disabled={page === 0} onPress={() => setOffset({ key, page: page - 1 })} />
        <AppButton label="Next period" variant="secondary" compact disabled={start + pageSize >= hours.length} onPress={() => setOffset({ key, page: page + 1 })} />
      </View> : null}
      <Card style={{ padding: 16, gap: 0 }}>
        {visible.map(hour => <View key={hour.timestamp}
          style={{ backgroundColor: hour.timestamp === selectedTimestamp ? colors.selectedColumn : "transparent", paddingVertical: 14, borderBottomWidth: 1, borderBottomColor: colors.line, gap: 6 }}>
          <View style={{ flexDirection: "row", justifyContent: "space-between", gap: 8 }}>
            <Text style={{ fontSize: 15, fontWeight: "600" }}>{momentCaption(hour.timestamp, data.timeZoneId)}</Text>
            <Text style={{ fontSize: 17, fontWeight: "700" }}>{amount(hour.actualKw, "kW")}</Text>
          </View>
          <Text style={{ fontSize: 13, color: colors.ink2 }}>{t("Produced")}: {amount(hour.observedEnergyKwh, "kWh")}</Text>
          <View style={{ flexDirection: "row", flexWrap: "wrap", justifyContent: "space-between", gap: 8 }}>
            <Text style={{ fontSize: 13, color: colors.ink3 }}>{t("Expected")}: {amount(hour.expectedKw, "kW")}</Text>
            <Text style={{ fontSize: 13, color: colors.ink2 }}>{t(productionStatus(hour, data.currentHour?.timestamp))}</Text>
          </View>
          <MiniRangeBar actual={hour.actualKw} lower={hour.lowerKw} upper={hour.upperKw} maximum={maximum} />
          {hour.partial && hour.expectedSeconds > 0 ? <Text style={{ fontSize: 13, color: colors.ink3 }}>
            {t("Partial interval · {0}% covered", Math.round(100 * hour.coveredSeconds / hour.expectedSeconds))}
          </Text> : null}
        </View>)}
        {!visible.length ? <Text style={{ color: colors.ink2, paddingVertical: 16 }}>{t("No data")}</Text> : null}
      </Card>
    </> : null}
    <WeatherAttribution />
  </Screen>;
}
