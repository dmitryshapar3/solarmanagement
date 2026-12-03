using System.Globalization;
using DeyeSolar.Web.Auth;
using DeyeSolar.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace DeyeSolar.Web.Integrations;

/// <summary>Owner opt-in stored against the exact, immutable, installation-owned socket binding.</summary>
public sealed class SocketIdleOffSettings(IDbContextFactory<DeyeSolarDbContext> factory,
    InteractiveSecurityContext security, TimeProvider clock)
{
    internal const string Section = "SocketIdleOff";
    internal sealed record Setting(Guid Revision, DateTimeOffset EnabledAt)
    {
        public static Setting? Parse(string? value)
        {
            var fields = value?.Split('/');
            if (fields is not [var rev, var time] || !Guid.TryParseExact(rev, "N", out var revision)
                || revision == Guid.Empty || !long.TryParse(time, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
                || ticks < DateTimeOffset.UnixEpoch.Ticks || ticks > DateTimeOffset.MaxValue.Ticks) return null;
            return new(revision, new DateTimeOffset(ticks, TimeSpan.Zero));
        }

        public override string ToString() => $"{Revision:N}/{EnabledAt.UtcTicks.ToString(CultureInfo.InvariantCulture)}";
    }

    internal static async Task<Setting?> ReadAsync(DeyeSolarDbContext db, Guid deviceId, CancellationToken ct)
    {
        var key = deviceId.ToString("D");
        return Setting.Parse(await db.AppSettings.AsNoTracking().Where(s => s.Section == Section && s.Key == key)
            .Select(s => s.Value).SingleOrDefaultAsync(ct));
    }

    public async Task SetAsync(Guid deviceId, bool enabled, Guid? expectedRevision, CancellationToken ct)
    {
        // An unattended OFF policy is a device control rule, not just a display preference.
        await security.EnsureAsync(InstallationPermission.ManageRules, ct);
        await security.EnsureAsync(InstallationPermission.ControlDevices, ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await InstallationMutationGuard.EnsureEnabledAsync(db, ct);
        var binding = await db.IntegrationDeviceBindings.AsNoTracking().SingleOrDefaultAsync(b => b.Id == deviceId && b.Kind == "socket", ct);
        if (binding is null) throw new ArgumentException("Choose a socket from this installation.");
        var instance = await IntegrationPersistenceGuard.LockInstanceAsync(db, binding.InstanceId, ct);
        if (enabled && (!binding.Enabled || instance?.State != "enabled"
            || SocketCommandLifecycle.Capabilities(binding) is not { CanMeasurePower: true, CanSwitch: true }))
            throw new ArgumentException("This socket does not support idle shutoff.");
        var key = deviceId.ToString("D");
        var row = await db.AppSettings.SingleOrDefaultAsync(s => s.Section == Section && s.Key == key, ct);
        var previous = Setting.Parse(row?.Value);
        if (previous?.Revision != expectedRevision) throw new ArgumentException("The idle shutoff setting changed. Refresh the device.");
        if (enabled && previous is not null || !enabled && row is null) return;
        await security.EnsureAsync(InstallationPermission.ManageRules, ct);
        await security.EnsureAsync(InstallationPermission.ControlDevices, ct);
        if (enabled)
        {
            if (row is null)
            {
                row = new AppSetting { Section = Section, Key = key };
                db.AppSettings.Add(row);
            }
            row.Value = new Setting(Guid.NewGuid(), clock.GetUtcNow()).ToString();
        }
        else db.AppSettings.Remove(row!);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }
}
