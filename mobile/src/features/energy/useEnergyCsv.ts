import { File, Paths } from "expo-file-system";
import * as Sharing from "expo-sharing";
import { useCallback, useState } from "react";
import { useFocusEffect } from "@react-navigation/native";
import { useAuth } from "../../application/AuthContext";
import { useScopedAction } from "../../application/useScopedAction";
import { useScreenRefresh } from "../../core/ScreenRefreshContext";

type CsvReport = "production" | "grid-export" | "energy-balance";

export function useEnergyCsv(report: CsvReport, key: string) {
  const { api } = useAuth();
  const [error, setError] = useState<string | null>(null);
  const scope = useScopedAction(api, `${report}:${key}`, () => setError(null));
  useFocusEffect(useCallback(() => scope.cancel, [scope.cancel]));
  useScreenRefresh(() => {}, scope.busy !== null);
  const share = (read: (signal: AbortSignal) => Promise<string>) => scope.run("csv", async context => {
    if (!await Sharing.isAvailableAsync()) throw new Error("File sharing is unavailable on this device.");
    if (!context.isCurrent()) return;
    const csv = await read(context.signal);
    if (!context.isCurrent()) return;
    const file = new File(Paths.cache, `SmartSolar-${report}-${Date.now()}.csv`);
    try {
      file.write(csv);
      if (context.isCurrent()) await Sharing.shareAsync(file.uri, { mimeType: "text/csv", UTI: "public.comma-separated-values-text" });
    } finally { if (file.exists) file.delete(); }
  }, { started: () => setError(null), failed: e => setError(e instanceof Error ? e.message : "The latest data could not be loaded.") });
  return { share, sharing: scope.busy !== null, error };
}
