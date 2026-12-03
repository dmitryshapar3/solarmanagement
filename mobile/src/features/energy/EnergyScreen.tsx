import { useCallback, useEffect, useState } from "react";
import { useRoute, type RouteProp } from "@react-navigation/native";
import type { RootTabsParamList } from "../../application/navigationTypes";
import { Screen, Header, SegmentedControl } from "../../core/components";
import { useAuth } from "../../application/AuthContext";
import { useLanguage } from "../../application/LanguageContext";
import { useFocusedResource } from "./useFocusedResource";
import { ProductionView } from "../generation/ProductionView";
import { ExportView } from "../sales/ExportView";
import { BalanceView } from "./BalanceView";
import { EnergyPeriodFilters } from "./EnergyPeriodFilters";
import { energyWindow, type EnergySelection } from "./energySelection";
import { zonedDate } from "./chartPolicy";
export function EnergyScreen() {
  const { t } = useLanguage(); const { api } = useAuth(); const [segment, setSegment] = useState<"Production" | "Export" | "Balance">("Production");
  const [storedSelection, setSelection] = useState<EnergySelection>({ period: "Day" });
  const [reportedToday, setReportedToday] = useState<string>();
  const route = useRoute<RouteProp<RootTabsParamList, "Energy">>();
  useEffect(() => { if (route.params?.segment) setSegment(route.params.segment); }, [route.params]);
  const inverter = useFocusedResource("energy-dashboard", useCallback((signal: AbortSignal, force: boolean) => force ? api.refreshDashboard(signal) : api.getDashboard(signal), [api]), api);
  const settings = useFocusedResource("energy-site", useCallback((signal: AbortSignal) => api.getSiteSettings(signal), [api]), api);
  const monthZone = segment === "Production" ? settings.data?.solarEstimate.timeZoneId : settings.data?.solarSales.timeZoneId;
  const localToday = reportedToday ?? zonedDate(new Date(), storedSelection.period === "CalendarMonth" ? monthZone ?? inverter.data?.timeZoneId : inverter.data?.timeZoneId);
  const selection = { ...storedSelection, reportingMonthStartDay: settings.data?.gridPurchase?.reportingMonthStartDay };
  const dataSelection = selection.period === "CalendarMonth" ? { ...selection, date: energyWindow(selection, localToday).date } : selection;
  const changeSegment = (value: "Production" | "Export" | "Balance") => {
    setSelection(current => current.date ? current : current.period === "CalendarMonth" ? { ...current, date: dataSelection.date } : { ...current, date: localToday, implicitDate: true });
    setSegment(value);
  };
  return <Screen refreshing={inverter.loading || settings.loading} onRefresh={() => Promise.all([inverter.refresh(true), settings.refresh()]).then(() => {})}><Header title="Energy" /><SegmentedControl options={[{label:t("Production"), value:"Production"},{label:t("Export"),value:"Export"},{label:t("Energy balance"),value:"Balance"}]} value={segment} onChange={changeSegment} />
    <EnergyPeriodFilters selection={selection} today={localToday} onChange={setSelection} />
    {segment === "Production" ? <ProductionView selection={dataSelection} onTodayResolved={setReportedToday} inverter={inverter.data?.inverter} timeZoneId={selection.period === "CalendarMonth" ? monthZone ?? inverter.data?.timeZoneId : inverter.data?.timeZoneId} /> : segment === "Export" ? <ExportView selection={dataSelection} onTodayResolved={setReportedToday} /> : <BalanceView selection={dataSelection} onTodayResolved={setReportedToday} />}
  </Screen>;
}
