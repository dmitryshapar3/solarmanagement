using SolarManagement.Integrations.Contracts;
using SolarManagement.SmartSockets.Contracts;

namespace DeyeSolar.Web.Integrations;

public static class SocketOperationalStatus
{
    public static (string Status, string? ErrorCode) Assess(ProviderSocketTelemetry data, DateTimeOffset now)
    {
        if (data.Online != true) return ("unknown", null);
        var charging = data.OperatingProfile == "electric_vehicle_charging";
        if ((data.OperationalErrorObservedAt ?? data.ObservedAt) is { } reported && IsFresh(reported, now))
        {
            if (data.OperationalErrorCode == "audi_charging_error") return ("error", "audi_charging_error");
            if (data.OperationalErrorCode == "device_reported_error") return ("error", "device_reported_error");
        }
        // Some plugs return power in a direct status response but do not expose a device sample timestamp.
        // Use the time of that response for display only, never for idle-off or charging commands.
        var sampled = data.PowerObservedAt ?? data.ObservedAt ?? (charging ? (DateTimeOffset?)null : data.ReceivedAt);
        if (sampled is null || !IsFresh(sampled.Value, now)) return ("unknown", null);
        return data.CurrentPowerWatts switch
        {
            > 0 => (charging ? "charging" : "active", null),
            0 when !charging || data.IsOn is false => ("idle", null),
            _ => ("unknown", null)
        };
    }

    public static int? VisibleWatts(SocketState state, DateTimeOffset now) =>
        state.Reachability == Reachability.Online && ((state.PowerObservedAt ?? state.ObservedAt) is not { } sampled
            || IsFresh(sampled, now)) ? state.CurrentPower?.Value : null;

    private static bool IsFresh(DateTimeOffset sample, DateTimeOffset now) =>
        sample <= now && now - sample <= TimeSpan.FromMinutes(10);
}
