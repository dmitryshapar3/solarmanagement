using SolarManagement.SmartSockets.Contracts;

namespace DeyeSolar.Web.Workers;

/// <summary>In-memory evidence only; startup and discontinuities require a new measured load.</summary>
internal sealed class SocketIdleProof
{
    public const int IdleWatts = 5, LoadWatts = 10;
    public static readonly TimeSpan IdleDuration = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan MaximumObservationAge = TimeSpan.FromSeconds(75);
    private static readonly TimeSpan MaximumSampleGap = TimeSpan.FromSeconds(75);
    private DateTimeOffset? _lastClock, _lastObservation, _idleSince;
    private int? _lastWatts;
    private int _loadSamples;
    private bool _armed;
    private bool _attempted;

    public bool Observe(SocketState state, DateTimeOffset now, DateTimeOffset notBefore)
    {
        var clockBackwards = _lastClock is { } clock && now < clock;
        _lastClock = now;
        if (clockBackwards || state.Reachability != Reachability.Online || state.Power != SwitchState.On
            || state.CurrentPower is not { Value: >= 0 } power
            || state.PowerObservedAt is not { } at || at < notBefore || at > now || now - at > MaximumObservationAge)
        {
            Clear();
            // An acknowledged physical OFF ends the ON session. Missing/unknown data does not.
            if (state.Reachability == Reachability.Online && state.Power == SwitchState.Off
                && state.ObservedAt is { } off && off >= notBefore && off <= now && now - off <= MaximumObservationAge)
                _attempted = false;
            return false;
        }
        if (_lastObservation is { } last)
        {
            if (at == last)
            {
                // A cached duplicate contributes no elapsed time; contradictory values invalidate proof.
                if (power.Value != _lastWatts) Clear();
                return false;
            }
            if (at < last) { Clear(); return false; }
            if (at - last > MaximumSampleGap) Clear();
        }
        _lastObservation = at;
        _lastWatts = power.Value;
        if (_attempted) return false;
        if (power.Value > LoadWatts)
        {
            _idleSince = null;
            _loadSamples = Math.Min(2, _loadSamples + 1);
            _armed |= _loadSamples == 2;
            return false;
        }
        _loadSamples = 0;
        if (power.Value > IdleWatts)
        {
            _idleSince = null;
            return false;
        }
        if (!_armed) return false;
        _idleSince ??= at;
        if (at - _idleSince.Value < IdleDuration) return false;
        // Never replay the same ON session, even on provider rejection or uncertain transport.
        _attempted = true;
        return true;
    }

    public void Missing()
    {
        Clear();
    }

    private void Clear()
    {
        _lastObservation = _idleSince = null;
        _lastWatts = null;
        _armed = false;
        _loadSamples = 0;
    }
}
