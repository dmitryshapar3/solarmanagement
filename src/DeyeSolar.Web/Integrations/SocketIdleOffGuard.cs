using DeyeSolar.Web.Data;
using Microsoft.EntityFrameworkCore;
using SolarManagement.SmartSockets.Contracts;

namespace DeyeSolar.Web.Integrations;

/// <summary>Fences an idle decision at durable command intent and again before provider dispatch.</summary>
internal static class SocketIdleOffGuard
{
    internal sealed record Decision(Guid Device, Guid Instance, Guid SettingsRevision, long Revision, long Generation,
        long PreviousCommandMarker, DateTimeOffset EvaluatedAt, DateTimeOffset ObservedAt, TimeProvider Clock);

    private static readonly AsyncLocal<Decision?> Active = new();
    public static bool IsActive => Active.Value is not null;

    public static IDisposable Enter(Decision decision)
    {
        var previous = Active.Value;
        Active.Value = decision;
        return new Scope(previous);
    }

    internal static IQueryable<Redesign.ActivityEvent> CommandEvents(DeyeSolarDbContext db, string device)
        => db.ActivityEvents.AsNoTracking().Where(e => e.DeviceId == device && (e.Kind == "command.manual" || e.Kind == "command.automation"));

    internal static async Task<long> MarkerAsync(DeyeSolarDbContext db, string device, CancellationToken ct)
        => await CommandEvents(db, device).MaxAsync(e => (long?)e.Id, ct) ?? 0;

    public static async Task ValidateAsync(DeyeSolarDbContext db, IntegrationDeviceBindingEntity binding,
        long revision, long generation, bool desiredOn, CancellationToken ct, long? ownMarker = null)
    {
        if (Active.Value is not { } expected) return;
        if (desiredOn || binding.Id != expected.Device || binding.InstanceId != expected.Instance || revision != expected.Revision || generation != expected.Generation
            || SocketCommandLifecycle.Capabilities(binding) is not { CanMeasurePower: true, CanSwitch: true }
            || (await SocketIdleOffSettings.ReadAsync(db, binding.Id, ct))?.Revision != expected.SettingsRevision)
            throw new AutomationDecisionExpiredException();

        var id = binding.Id.ToString("D");
        if (await db.TriggerRules.AsNoTracking().AnyAsync(r => r.Enabled && r.EntityId == id, ct)
            || await MarkerAsync(db, id, ct) != (ownMarker ?? expected.PreviousCommandMarker))
            throw new AutomationDecisionExpiredException();

        var now = expected.Clock.GetUtcNow();
        if (now < expected.EvaluatedAt || now - expected.ObservedAt > Workers.SocketIdleProof.MaximumObservationAge)
            throw new AutomationDecisionExpiredException();
    }

    public static void ValidateFreshObservation(SocketState state)
    {
        if (Active.Value is not { } expected) return;
        var now = expected.Clock.GetUtcNow();
        if (state.DeviceId.Value != expected.Device || state.Reachability != Reachability.Online || state.Power != SwitchState.On
            || state.CurrentPower is not { Value: >= 0 and <= Workers.SocketIdleProof.IdleWatts }
            || state.PowerObservedAt is not { } observed || observed < expected.ObservedAt || observed > now
            || now < expected.EvaluatedAt || now - observed > Workers.SocketIdleProof.MaximumObservationAge)
            throw new AutomationDecisionExpiredException();
    }

    private sealed class Scope(Decision? previous) : IDisposable
    {
        public void Dispose() => Active.Value = previous;
    }
}
