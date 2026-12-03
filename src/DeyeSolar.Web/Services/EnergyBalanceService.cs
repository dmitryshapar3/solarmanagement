using DeyeSolar.Domain.Models;
using DeyeSolar.Domain.Options;
using DeyeSolar.Domain.Services;
using Microsoft.Extensions.Options;

namespace DeyeSolar.Web.Services;

public sealed record EnergyBalanceBucket(DateTimeOffset Start, DateTimeOffset End, int ExpectedHours,
    int MeasuredHours, int ValuedHours, decimal? GrossImportKwh, decimal? PurchasedKwh,
    decimal? PurchasePln, decimal? FixedFeesPln, decimal? ExportCreditPln, decimal? NetPln, decimal? KnownNetPln)
{
    public bool IsPartial => MeasuredHours < ExpectedHours || ValuedHours < ExpectedHours;
}

public sealed record EnergyBalanceResult(ExportSalesResult Sales, GridPurchaseOptions Tariff,
    IReadOnlyList<EnergyBalanceBucket> Buckets, EnergyBalanceBucket Total)
{
    public bool Configured => Tariff.MonthlyFeePln.HasValue && Tariff.PricePlnPerKwh.HasValue;
}

public sealed class EnergyBalanceService(IExportSalesService sales, IOptionsMonitor<GridPurchaseOptions> options)
{
    public async Task<EnergyBalanceResult> ReadAsync(ExportSalesRequest request, CancellationToken ct)
    {
        var source = await sales.ReadBalanceSourceAsync(request, ct);
        var tariff = options.CurrentValue with { };
        return EnergyBalanceCalculator.Calculate(source, tariff.IsValid() ? tariff : new());
    }
}

public static class EnergyBalanceCalculator
{
    public static EnergyBalanceResult Calculate(ExportSalesResult source, GridPurchaseOptions tariff)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(source.TimeZoneId);
        var asOf = source.UpdatedAt ?? source.End;
        var completed = source.UpdatedAt is { } updated
            ? new DateTimeOffset(updated.UtcTicks - updated.UtcTicks % TimeSpan.TicksPerHour, TimeSpan.Zero)
            : source.End;
        var samples = (source.Hours ?? []).ToDictionary(hour => hour.Start);
        var midnightCache = new Dictionary<DateOnly, DateTimeOffset>();
        DateTimeOffset Midnight(DateOnly day)
        {
            if (!midnightCache.TryGetValue(day, out var midnight))
                midnightCache[day] = midnight = new(TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(TimeOnly.MinValue), zone), TimeSpan.Zero);
            return midnight;
        }
        var contractStart = Midnight(source.ContractStartDate);

        var measured = source.Buckets.Select(bucket => Read(bucket.Start, bucket.End)).ToArray();
        return new(source, tariff, measured, Combine(source.Start, source.End, measured));

        EnergyBalanceBucket Read(DateTimeOffset start, DateTimeOffset end)
        {
            var until = completed < end ? completed : end;
            var expected = 0;
            var observed = 0;
            var valued = 0;
            decimal gross = 0, purchased = 0, sold = 0, knownVariableNet = 0;
            for (var at = start; at < until; at = at.AddHours(1))
            {
                expected++;
                if (!samples.TryGetValue(at, out var hour) || hour.ImportKwh is not { } incoming
                    || hour.ExportKwh is not { } outgoing) continue;

                observed++;
                gross += incoming;
                var eligible = at >= contractStart;
                // The prosumer's supplier nets billing-meter imports and exports inside each hour,
                // never between hours. This is a Deye-based estimate under that rule.
                var billable = eligible ? Math.Max(0, incoming - outgoing) : incoming;
                purchased += billable;
                var credit = eligible ? hour.EnergyValuePln * ExportSalesCalculator.DepositMultiplier : 0;
                if (credit is not { } effectiveCredit) continue;
                valued++;
                sold += effectiveCredit;
                if (tariff.PricePlnPerKwh is { } rate)
                    knownVariableNet += billable * rate - effectiveCredit;
            }
            // Post the whole calendar-day share in the local midnight bucket, even
            // before a meter hour completes. Neither DST nor the report window moves it.
            decimal? fees = null;
            if (tariff.MonthlyFeePln is { } monthly)
            {
                if (expected > 0) fees = 0;
                var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(start, zone).DateTime);
                for (var at = Midnight(day); at < end && at <= asOf; at = Midnight(day = day.AddDays(1)))
                    if (at >= start) fees = (fees ?? 0) + monthly / DateTime.DaysInMonth(day.Year, day.Month);
            }
            return Make(start, end, expected, observed, valued, observed == 0 ? null : gross,
                observed == 0 ? null : purchased, observed == 0 ? null : purchased * tariff.PricePlnPerKwh,
                fees, valued == 0 ? null : sold,
                valued == 0 || !tariff.PricePlnPerKwh.HasValue ? null : knownVariableNet + fees);
        }
    }

    private static EnergyBalanceBucket Combine(DateTimeOffset start, DateTimeOffset end, IReadOnlyList<EnergyBalanceBucket> buckets)
    {
        decimal? Sum(Func<EnergyBalanceBucket, decimal?> selector)
        {
            var values = buckets.Select(selector).Where(value => value.HasValue).ToArray();
            return values.Length == 0 ? null : values.Sum();
        }
        var knownNet = Sum(row => row.KnownNetPln);
        if (knownNet.HasValue)
            knownNet += buckets.Where(row => !row.KnownNetPln.HasValue).Sum(row => row.FixedFeesPln ?? 0);
        return Make(start, end, buckets.Sum(row => row.ExpectedHours), buckets.Sum(row => row.MeasuredHours),
            buckets.Sum(row => row.ValuedHours), Sum(row => row.GrossImportKwh), Sum(row => row.PurchasedKwh),
            Sum(row => row.PurchasePln), Sum(row => row.FixedFeesPln), Sum(row => row.ExportCreditPln), knownNet);
    }

    private static EnergyBalanceBucket Make(DateTimeOffset start, DateTimeOffset end, int expected, int observed,
        int valued, decimal? gross, decimal? purchased, decimal? purchase, decimal? fees, decimal? credit, decimal? knownNet)
    {
        // Partial components remain inspectable, but a missing hour or rate cannot produce a
        // plausible-looking total. Negative value is a model output, not a balance payable out.
        var net = expected > 0 && observed == expected && valued == expected ? purchase + fees - credit : null;
        return new(start, end, expected, observed, valued, gross, purchased, purchase, fees, credit, net, knownNet);
    }
}
