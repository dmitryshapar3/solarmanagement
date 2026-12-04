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
            CurrentPowerW = online ? state.CurrentPower?.Value : null };
    }

    public static bool IsKnown(SocketState state, DateTimeOffset now) =>
        state.Reachability == Reachability.Online && state.Power != SwitchState.Unknown &&
        (state.ObservedAt is null || now - state.ObservedAt <= TimeSpan.FromMinutes(10));

    public static bool HasRefreshResult(SocketState state, DateTimeOffset now) => IsKnown(state, now) ||
        (state.Reachability == Reachability.Online && state.CurrentPower.HasValue &&
         state.ObservedAt is { } time && time <= now && now - time <= TimeSpan.FromMinutes(10));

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
