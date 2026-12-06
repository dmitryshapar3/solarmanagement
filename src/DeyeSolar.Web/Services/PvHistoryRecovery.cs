using System.Text.Json;
using DeyeSolar.Domain.Options;
using DeyeSolar.Domain.Services;
using DeyeSolar.Web.Data;
using DeyeSolar.Web.Integrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SolarManagement.Inverters.Contracts;
using SolarManagement.Integrations.Contracts;

namespace DeyeSolar.Web.Services;

internal sealed record PvRecoveryCursor(DateTimeOffset Through, DateTimeOffset NextAttempt, int Failures, string Source, DateTimeOffset RecentDue = default, int RecentOffset = 0, int RecentFailures = 0, DateTimeOffset RecentAnchor = default);

internal static class PvRecoveryPolicy
{
    public static readonly TimeSpan Window = TimeSpan.FromHours(12);
    private const int RecentSlices = 4;
    private static readonly TimeSpan RecentInterval = TimeSpan.FromMinutes(15);

    public static (DateTimeOffset Start, DateTimeOffset End) RecentWindow(PvRecoveryCursor cursor, DateTimeOffset now)
    {
        var offset = Math.Clamp(cursor.RecentOffset, 0, RecentSlices - 1);
        var stable = FloorHour(now.AddHours(-1));
        var anchor = offset == 0 && cursor.RecentFailures == 0 || cursor.RecentAnchor == default
            ? stable : cursor.RecentAnchor;
        var end = anchor - offset * Window;
        return (end - Window, end);
    }

    public static PvRecoveryCursor NextRecent(PvRecoveryCursor cursor, DateTimeOffset now, bool failed, bool supported)
    {
        var anchor = RecentWindow(cursor, now).End + Math.Clamp(cursor.RecentOffset, 0, RecentSlices - 1) * Window;
        if (!supported)
            return cursor with { RecentDue = now.AddHours(12), RecentFailures = 0, RecentOffset = 0, RecentAnchor = default };
        if (failed && cursor.RecentFailures < 2)
            return cursor with { RecentDue = now.AddMinutes(5 * (1 << cursor.RecentFailures)),
                RecentFailures = cursor.RecentFailures + 1, RecentAnchor = anchor };
        var next = (Math.Clamp(cursor.RecentOffset, 0, RecentSlices - 1) + 1) % RecentSlices;
        return cursor with { RecentDue = now + RecentInterval, RecentFailures = 0,
            RecentOffset = next, RecentAnchor = next == 0 ? default : anchor };
    }
    public static bool Matches(SolarEstimateOptions config, InverterConnectionOptions source) =>
        config.SolarPowerIsPvDcConfirmed && config.ConfirmedInverterKey == source.DeviceKey && Guid.TryParse(source.DeviceKey, out _);

    public static PvRecoveryCursor Select(DateTimeOffset now, PvRecoveryCursor? stored, string source)
    {
        var stable = FloorHour(now.AddHours(-1));
        if (stored is null || stored.Source != source || stored.Failures is < 0 or > 3 || stored.Through > stable || stored.Through <= stable.AddDays(-90))
            return new(stable, now, 0, source, stored?.Source == source ? stored.RecentDue : now.AddMinutes(30));
        return stored;
    }

    public static PvRecoveryCursor Next(PvRecoveryCursor cursor, DateTimeOffset now, bool failed, bool supported) => !supported
        ? cursor with { NextAttempt = now.AddHours(12), Failures = 0 }
        : failed && cursor.Failures < 3
            ? cursor with { NextAttempt = now.AddMinutes(5 * (1 << cursor.Failures)), Failures = cursor.Failures + 1 }
            : cursor with { Through = cursor.Through - Window, Failures = 0, NextAttempt = now.AddMinutes(5) };

    public static DateTimeOffset FloorHour(DateTimeOffset value) => new(value.UtcTicks - value.UtcTicks % TimeSpan.TicksPerHour, TimeSpan.Zero);
}

/// <summary>Tenant-scoped recovery. Never substitutes weather or missing PV with zero, and never modifies a live row.</summary>
public sealed class PvHistoryRecovery(ISolarHistoryStore liveHistory, DynamicInverterGateway gateway,
    IDbContextFactory<DeyeSolarDbContext> factory, IOptionsMonitor<InverterConnectionOptions> devices,
    IOptionsMonitor<SolarEstimateOptions> options, TimeProvider clock, ILogger<PvHistoryRecovery> logger)
{
    private const string Section = "SolarRecovery";
    private const string Key = "PvCursor";
    public async Task RunCycleAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var device = devices.CurrentValue;
        if (!PvRecoveryPolicy.Matches(options.CurrentValue, device) || !Guid.TryParse(device.DeviceKey, out var id)) return;
        var source = InverterRefreshIdentity.Capture(device);
        bool IsCurrent() => source.Matches(devices.CurrentValue) && PvRecoveryPolicy.Matches(options.CurrentValue, device);
        var fingerprint = $"{device.DeviceKey}/{device.ConnectionIdentity}/{device.Revision}/{device.Generation}";
        await using var db = await factory.CreateDbContextAsync(ct);
        var state = await db.AppSettings.SingleOrDefaultAsync(s => s.Section == Section && s.Key == Key, ct);
        PvRecoveryCursor? stored = null;
        if (state is not null)
            try { stored = JsonSerializer.Deserialize<PvRecoveryCursor>(state.Value); }
            catch (JsonException) { logger.LogWarning("Reloading an invalid PV recovery cursor."); }
        var cursor = PvRecoveryPolicy.Select(now, stored, fingerprint);
        var recent = cursor.RecentDue != default && now >= cursor.RecentDue;
        if (!recent && cursor.NextAttempt > now) return;
        var (start, windowEnd) = recent ? PvRecoveryPolicy.RecentWindow(cursor, now) :
            (cursor.Through - PvRecoveryPolicy.Window, cursor.Through);
        var from = start.AddMinutes(-10);
        var through = windowEnd.AddMinutes(10);
        ProviderPvHistory? batch = null;
        var failed = false;
        var supported = true;
        try
        {
            var samples = await liveHistory.ReadAsync(device.DeviceKey, from, through, ct);
            if (SolarEnergyIntegration.Integrate(samples, start, windowEnd).Partial)
            {
                batch = await gateway.ReadPvHistoryAsync(device, from, through, ct);
                supported = batch is not null;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            failed = true;
            logger.LogWarning("PV archive window unavailable ({ErrorType}).", exception.GetType().Name);
        }
        if (!IsCurrent()) return;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (!await IntegrationPersistenceGuard.LockCurrentAsync(db, id, device.Revision, device.Generation, ct) || !IsCurrent()) return;
        var inserted = 0;
        if (batch is not null)
        {
            var present = await db.Readings.AsNoTracking().Where(r => r.SolarDeviceSn == device.DeviceKey && r.SolarPowerValid
                && r.SolarObservedAt >= from.UtcDateTime && r.SolarObservedAt < through.UtcDateTime)
                .Select(r => r.SolarObservedAt!.Value).Distinct().ToListAsync(ct);
            var existing = present.ToHashSet();
            foreach (var s in batch.PvSamples.OrderBy(s => s.ObservedAt))
                if (existing.Add(s.ObservedAt.UtcDateTime))
                {
                    inserted++;
                    db.Readings.Add(new Reading
                    {
                    InverterId = id,
                    ConfigurationRevision = device.Revision,
                    RuntimeGeneration = device.Generation,
                    SolarDeviceSn = device.DeviceKey,
                    SolarObservedAt = s.ObservedAt.UtcDateTime,
                    Timestamp = s.ObservedAt.UtcDateTime,
                    SolarPowerValid = true,
                    SolarProduction = s.PowerWatts,
                    DataSource = "DeyePvArchive"
                    });
                }
        }
        if (state is null) db.AppSettings.Add(state = new AppSetting { Section = Section, Key = Key });
        var next = recent
            ? PvRecoveryPolicy.NextRecent(cursor, now, failed, supported)
            : PvRecoveryPolicy.Next(cursor, now, failed, supported);
        state.Value = JsonSerializer.Serialize(next);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        if (recent && batch is not null)
            logger.LogInformation("PV recent archive {FromUtc:o}–{ThroughUtc:o}: {SourceSamples} source samples, {InsertedSamples} missing samples filled.",
                start, windowEnd, batch.PvSamples.Count, inserted);
    }
}
