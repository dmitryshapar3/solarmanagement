import { View } from "react-native";
import { useLanguage } from "../../application/LanguageContext";
import type { Device } from "../../core/api/types";
import { ThemedText as Text } from "../../core/components";
import { formatWatts } from "../../core/format";
import { useTheme } from "../../ui/theme/ThemeProvider";

function operationLabel(status: Device["operationalStatus"]): string {
  switch (status) {
    case "charging": return "Charging";
    case "active": return "Load active";
    case "idle": return "Idle";
    case "error": return "Device reported an error";
    default: return "Unknown";
  }
}

export function DeviceStatus({ device, sending = false }: { device?: Device | null; sending?: boolean }) {
  const { t } = useLanguage();
  const { colors } = useTheme();
  const connection = device ? t(device.online ? "Online" : "Offline") : t("Unknown");
  const switchState = sending ? t("Sending…") : device?.stateKnown ? t(device.isOn ? "On" : "Off") : null;
  const power = device?.currentPowerW;
  return <View style={{ gap: 3 }}>
    <Text style={{ color: colors.ink2, fontSize: 13 }}>{connection}{switchState ? ` · ${switchState}` : ""}</Text>
    <Text style={{ color: device?.operationalStatus === "error" ? colors.criticalText : colors.ink2, fontSize: 13 }}>{t(operationLabel(device?.operationalStatus))}{typeof power === "number" && Number.isFinite(power) ? ` · ${formatWatts(power)}` : ""}</Text>
  </View>;
}
