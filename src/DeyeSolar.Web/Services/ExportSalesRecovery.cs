using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeyeSolar.Domain.Options;
using DeyeSolar.Web.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SolarManagement.Inverters.Contracts;

namespace DeyeSolar.Web.Services;

/// <summary>Tenant-owned, independently scheduled historical sales recovery. Durable storage remains authoritative.</summary>
public sealed class ExportSalesRecovery(ExportSalesService sales, IOptionsMonitor<SolarSalesOptions> options,
    IOptionsMonitor<InverterConnectionOptions> devices, IDbContextFactory<DeyeSolarDbContext> factory,
    TimeProvider clock, ILogger<ExportSalesRecovery> logger)
{
    internal const string Section = "ExportRecovery";
    private readonly SemaphoreSlim _cycle = new(1, 1);
    private static readonly TimeSpan RecentInterval = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan AttemptBudget = TimeSpan.FromSeconds(35);

    public async Task RunCycleAsync(CancellationToken ct)
    {
        if (!await _cycle.WaitAsync(0, ct)) return;
        try
        {
            var config = options.CurrentValue;
            var now = clock.GetUtcNow();
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, TimeZoneInfo.FindSystemTimeZoneById(config.TimeZoneId)).DateTime);
            var first = config.ContractStartDate;
            if (first > today) return;

            var common = new { First = first, Zone = config.TimeZoneId };
            var priceKey = Key(new { common, config.PriceSource, config.PriceFeedUrl });
            var gridKey = Key(new { common, Device = InverterRefreshIdentity.Capture(devices.CurrentValue).ConfigurationHash });
            await Task.WhenAll(config.PriceSource == "manual" ? Task.CompletedTask
                    : RecoverAsync("Prices", priceKey, first, today, 7, sales.RecoverPricesAsync, ct),
                RecoverAsync("Grid", gridKey, first, today, 1, sales.RecoverGridAsync, ct));
        }
        finally { _cycle.Release(); }
    }

    private static string Key(object value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value))));

    private async Task RecoverAsync(string stream, string identity, DateOnly first, DateOnly today, int batchDays,
        Func<DateOnly, DateOnly, CancellationToken, Task<bool>> recover, CancellationToken ct)
    {
        try
        {
            var now = clock.GetUtcNow();
            var state = await LoadAsync(stream, ct);
            if (state?.Identity != identity) state = new(identity, first, default, default, 0);
            if (state.NextAttempt > now) return;

            // Prefer a small recent slice occasionally, but maintain a separate rolling historical
            // cursor so unfillable days (or a recent outage) cannot starve the rest of the history.
            var recent = state.RecentDue <= now || first >= today;
            var from = recent ? (first < today ? today.AddDays(-1) : today) : state.NextDate;
            if (from < first || from >= today && !recent) from = first;
            var through = recent ? today : from.AddDays(Math.Min(batchDays - 1, today.DayNumber - from.DayNumber - 1));
            using var timeout = new CancellationTokenSource(AttemptBudget, clock);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            var recovered = false;
            try { recovered = await recover(from, through, linked.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Export {Stream} recovery reached its time budget", stream);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Export {Stream} recovery unavailable ({ErrorType})", stream, ex.GetType().Name);
            }
            ct.ThrowIfCancellationRequested();

            var failures = recovered ? 0 : Math.Min(state.Failures + 1, 5);
            // Foreground transport also honors provider Retry-After; durable exponential worker
            // cooldown prevents restarting the process from resetting background load.
            var cooldown = recovered ? TimeSpan.FromMinutes(4) : TimeSpan.FromMinutes(Math.Min(60, 5 * (1 << failures)));
            state = state with
            {
                NextDate = recent ? state.NextDate : through.AddDays(1) < today ? through.AddDays(1) : first,
                RecentDue = recent ? now + RecentInterval : state.RecentDue,
                NextAttempt = now + cooldown,
                Failures = failures
            };
            await SaveAsync(stream, state, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Export {Stream} recovery state unavailable ({ErrorType})", stream, ex.GetType().Name);
        }
    }

    private async Task<State?> LoadAsync(string stream, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var row = await db.AppSettings.AsNoTracking().SingleOrDefaultAsync(r => r.Section == Section && r.Key == stream, ct);
        if (row is null) return null;
        try { return JsonSerializer.Deserialize<State>(row.Value); }
        catch (JsonException) { return null; }
    }

    private async Task SaveAsync(string stream, State state, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var row = await db.AppSettings.SingleOrDefaultAsync(r => r.Section == Section && r.Key == stream, ct);
        if (row is null)
        {
            row = new AppSetting { Section = Section, Key = stream };
            db.AppSettings.Add(row);
        }
        row.Value = JsonSerializer.Serialize(state);
        // This is private maintenance state, not a settings edit. No config reload or tenant cancellation.
        await db.SaveChangesAsync(ct);
    }

    internal sealed record State(string Identity, DateOnly NextDate, DateTimeOffset RecentDue, DateTimeOffset NextAttempt, int Failures);
}
