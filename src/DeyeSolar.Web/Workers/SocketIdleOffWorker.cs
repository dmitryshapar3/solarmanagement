using DeyeSolar.Web.Data;
using DeyeSolar.Web.Integrations;
using Microsoft.EntityFrameworkCore;
using SolarManagement.SmartSockets.Contracts;

namespace DeyeSolar.Web.Workers;

internal sealed class SocketIdleOffWorker(IDbContextFactory<DeyeSolarDbContext> factory, ISmartSocketCatalog sockets,
    TimeProvider clock, ILogger<SocketIdleOffWorker> logger)
{
    private sealed record Source(Guid SettingRevision, Guid Instance, long Revision, long Generation);
    private sealed class Tracked(Source source, long marker, DateTimeOffset evidenceStart)
    {
        public Source Source { get; } = source;
        public long Marker { get; set; } = marker;
        public DateTimeOffset EvidenceStart { get; } = evidenceStart;
        public SocketIdleProof Proof { get; } = new();
    }
    private readonly Dictionary<Guid, Tracked> _tracks = new();
    private readonly DateTimeOffset _startedAt = clock.GetUtcNow();

    // Called only by the installation's serialized device polling cycle.
    public void Reset() => _tracks.Clear();

    public async Task EvaluateAsync(IReadOnlyDictionary<Guid, SocketBoundObservation> observations, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var settings = (await db.AppSettings.AsNoTracking().Where(s => s.Section == SocketIdleOffSettings.Section)
                .Select(s => new { s.Key, s.Value }).ToListAsync(ct))
            .Select(s => (Device: Guid.TryParseExact(s.Key, "D", out var id) ? id : Guid.Empty, Setting: SocketIdleOffSettings.Setting.Parse(s.Value)))
            .Where(s => s.Setting is not null && s.Device != Guid.Empty).ToDictionary(s => s.Device, s => s.Setting!);
        foreach (var removed in _tracks.Keys.Where(id => !settings.ContainsKey(id)).ToArray()) _tracks.Remove(removed);
        if (settings.Count == 0) return;

        foreach (var (id, setting) in settings)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (!observations.TryGetValue(id, out var item) || item.State.DeviceId.Value != id)
                {
                    if (_tracks.TryGetValue(id, out var missing)) missing.Proof.Missing();
                    continue;
                }
                var entityId = id.ToString("D");
                if (await db.TriggerRules.AsNoTracking().AnyAsync(r => r.Enabled && r.EntityId == entityId, ct))
                {
                    _tracks.Remove(id);
                    continue;
                }
                var source = new Source(setting.Revision, item.InstanceId, item.Revision, item.Generation);
                var command = await SocketIdleOffGuard.CommandEvents(db, entityId).OrderByDescending(e => e.Id)
                    .Select(e => new { e.Id, e.OccurredAt, e.ReasonCode }).FirstOrDefaultAsync(ct);
                var marker = command?.Id ?? 0;
                var now = clock.GetUtcNow();
                if (!_tracks.TryGetValue(id, out var state))
                    _tracks[id] = state = new(source, marker, _startedAt);
                else if (state.Source != source)
                    _tracks[id] = state = new(source, marker, now);
                else if (state.Marker != marker)
                {
                    if (command?.ReasonCode == "idle_off_requested")
                    {
                        // We do not allow rejection or an uncertain result to replay an OFF.
                        state.Marker = marker;
                        state.Proof.Missing();
                    }
                    else _tracks[id] = state = new(source, marker, now);
                }
                var notBefore = setting.EnabledAt > state.EvidenceStart ? setting.EnabledAt : state.EvidenceStart;
                if (command is not null && new DateTimeOffset(DateTime.SpecifyKind(command.OccurredAt, DateTimeKind.Utc)) is { } commanded
                    && commanded >= notBefore)
                    notBefore = commanded.AddTicks(1);
                if (!state.Proof.Observe(item.State, now, notBefore)) continue;

                var socket = await sockets.GetAsync(new(id), ct);
                if (socket.Capabilities is not { CanMeasurePower: true, CanSwitch: true }) continue;
                using var scope = SocketIdleOffGuard.Enter(new(id, item.InstanceId, setting.Revision, item.Revision, item.Generation, marker, now, item.State.PowerObservedAt!.Value, clock));
                var result = await socket.SetPowerAsync(new(new(Guid.NewGuid()), SwitchState.Off), ct);
                logger.LogInformation("Socket idle shutoff command finished with status {Status}", result.Status);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                Reset();
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (_tracks.TryGetValue(id, out var tracked)) tracked.Proof.Missing();
                logger.LogWarning("Socket idle shutoff unavailable ({ErrorType})", ex.GetType().Name);
            }
        }
    }
}
