using DeyeSolar.Web.Api;
using DeyeSolar.Web.Redesign;
using SolarManagement.SmartSockets.Contracts;

namespace DeyeSolar.Web.Components.Ui;

public static class DevicePresentation
{
    public static DeviceDto WithObservation(DeviceDto device, SocketState state, DateTimeOffset now)
    {
        if (!Guid.TryParse(device.Id, out var id) || id != state.DeviceId.Value) return device;
        var online = state.Reachability == Reachability.Online;
        var known = IsKnown(state, now);
        return device with { Online = online, StateKnown = known, IsOn = known && state.Power == SwitchState.On,
            CurrentPowerW = online && (PowerSampleTime(state) is not {} sample || IsFresh(sample, now)) ? state.CurrentPower?.Value : null,
            OperationalStatus = state.OperationalStatus, OperationalErrorCode = state.OperationalErrorCode };
    }

    public static (string Label, string Kind) OperationalStatus(string? status) => status switch
    {
        "charging" => ("Charging", "positive"),
        "active" => ("Load active", "positive"),
        "idle" => ("Idle", "neutral"),
        "error" => ("Device reported an error", "warning"),
        _ => ("Unknown", "neutral")
    };

    public static bool IsKnown(SocketState state, DateTimeOffset now) =>
        state.Reachability == Reachability.Online && state.Power != SwitchState.Unknown &&
        (state.ObservedAt is null || now - state.ObservedAt <= TimeSpan.FromMinutes(10));

    public static bool HasRefreshResult(SocketState state, DateTimeOffset now) =>
        state.Reachability == Reachability.Online &&
        (IsKnown(state, now) || state.OperationalStatus is "charging" or "active" or "idle" or "error" ||
         state.CurrentPower.HasValue && PowerSampleTime(state) is {} time && IsFresh(time, now));

    private static DateTimeOffset? PowerSampleTime(SocketState state) => state.PowerObservedAt ?? state.ObservedAt;
    private static bool IsFresh(DateTimeOffset sample, DateTimeOffset now) => sample <= now && now - sample <= TimeSpan.FromMinutes(10);

    public static DateTimeOffset? CurrentObservedStateSince(DeviceDto? device, DeviceHistoryDto? history)
    {
        if (device is not { Online: true, StateKnown: true } || history is null || history.Intervals.Count == 0)
            return null;
        var last = history.Intervals[^1];
        if (last.To != history.End || last.IsOn != device.IsOn || last.Evidence != "provider_observation")
            return null;
        var from = last.From;
        for (var index = history.Intervals.Count - 2; index >= 0; --index)
        {
            var previous = history.Intervals[index];
            if (previous.To != from || previous.IsOn != device.IsOn || previous.Evidence != "provider_observation")
                break;
            from = previous.From;
        }
        return from;
    }

    public static bool ManuallyPaused(DeviceDetailsDto? detail) => detail?.ControllingRules
        .Any(rule => !rule.Enabled && rule.PauseReason == "manual_override") == true;
}
