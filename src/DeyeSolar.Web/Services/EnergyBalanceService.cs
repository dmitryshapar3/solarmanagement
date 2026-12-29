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
    public decimal? FixedFeesDisplayPln { get; init; }
    public GridInvoice? Invoice { get; init; }
    public decimal? ImportDifferenceKwh => Invoice?.ImportKwh - Total.PurchasedKwh;
    // Both sides include tax and fixed charges. Neither includes a deposit transaction.
    public decimal? GrossDifferencePln => Invoice?.GrossPln - Total.PurchasePln - Total.FixedFeesPln;
    // When the observed fragments have exports too, a gross subtraction would mix two different measures.
    public decimal? DifferenceAfterPartialImportKwh => Coverage.PartialExportKwh == 0
        ? ImportDifferenceKwh - Coverage.PartialImportKwh : null;
    public bool TariffVerified { get; init; }
    public GridCoverage Coverage { get; init; } = new(0, null, null);
    public bool Configured => TariffVerified || Tariff.MonthlyFeePln.HasValue && Tariff.PricePlnPerKwh.HasValue;
}

public sealed class EnergyBalanceService(IExportSalesService sales, IOptionsMonitor<GridPurchaseOptions> options,
    IGridInvoiceSource? invoices = null, IOptionsMonitor<SolarSalesOptions>? salesOptions = null)
{
    public async Task<EnergyBalanceResult> ReadAsync(ExportSalesRequest request, CancellationToken ct)
    {
        var tariff = options.CurrentValue with { };
        var periods = invoices is null ? [] : await invoices.ReadAsync(ct);
        var selection = request;
        // A billing month is labelled by its start month. Explicit custom windows remain literal.
        if (request.Period == ExportSalesPeriod.Month && salesOptions is not null)
        {
            var matches = periods.Where(i => i.TimeZoneId == salesOptions.CurrentValue.TimeZoneId
                && i.From.Year == request.Date.Year && i.From.Month == request.Date.Month).ToArray();
            if (matches is [var period])
                selection = request with { Period = ExportSalesPeriod.Custom, From = period.From, Through = period.Through };
        }
        var source = await sales.ReadBalanceSourceAsync(selection, ct);
        return EnergyBalanceCalculator.Calculate(source with { Request = request }, tariff.IsValid() ? tariff : new(), periods);
    }
}

public static class EnergyBalanceCalculator
{
    public static EnergyBalanceResult Calculate(ExportSalesResult source, GridPurchaseOptions tariff,
        IReadOnlyList<GridInvoice>? periods = null)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(source.TimeZoneId);
        var asOf = source.UpdatedAt ?? source.End;
        var completed = source.UpdatedAt is { } updated
            ? new DateTimeOffset(updated.UtcTicks - updated.UtcTicks % TimeSpan.TicksPerHour, TimeSpan.Zero)
            : source.End;
        var samples = GridCoverage.UniqueHours(source.Hours ?? []);
        var midnightCache = new Dictionary<DateOnly, DateTimeOffset>();
        DateTimeOffset Midnight(DateOnly day)
        {
            if (!midnightCache.TryGetValue(day, out var midnight))
                midnightCache[day] = midnight = new(TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(TimeOnly.MinValue), zone), TimeSpan.Zero);
            return midnight;
        }
        var contractStart = Midnight(source.ContractStartDate);

        DateOnly LocalDate(DateTimeOffset date) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(date, zone).DateTime);
        var startsOn = LocalDate(source.Start);
        var endsOn = LocalDate(source.End.AddTicks(-1));
        var ledger = new GridSettlementCalendar(periods ?? [], source.TimeZoneId, tariff);
        var period = ledger.At(startsOn);
        var exact = period?.From == startsOn && period.Through == endsOn
            && Midnight(startsOn) == source.Start && Midnight(endsOn.AddDays(1)) == source.End;
        var postings = ledger.Fees(startsOn, endsOn).Select(f => (At: Midnight(f.Date), f.Fee))
            .Where(f => f.At <= asOf).ToArray();
        var measured = source.Buckets.Select(bucket => Read(bucket.Start, bucket.End)).ToArray();
        var total = Combine(source.Start, source.End, measured);
        // Daily cards show the charge already booked for their reporting month. The ledger,
        // interval totals, and CSV still count that charge only once at its actual posting time.
        var display = source.Request.Period == ExportSalesPeriod.Day
            ? source.Start <= asOf ? ledger.FixedFee(startsOn) : null
            : total.FixedFeesPln;
        var verified = ledger.Verified(startsOn, endsOn);
        var effective = verified && period?.Tariff is { } rates && period.Contains(endsOn)
            ? tariff with { MonthlyFeePln = rates.FixedFeesPln, PricePlnPerKwh = rates.PricePlnPerKwh } : tariff;
        return new(source, effective, measured, total)
        {
            FixedFeesDisplayPln = display, TariffVerified = verified,
            Invoice = exact && period?.GrossPln is not null ? period : null,
            Coverage = GridCoverage.From(samples, source.Start, total.ExpectedHours)
        };

        EnergyBalanceBucket Read(DateTimeOffset start, DateTimeOffset end)
        {
            var until = completed < end ? completed : end;
            var expected = 0;
            var observed = 0;
            var valued = 0;
            decimal gross = 0, purchased = 0, sold = 0;
            decimal? cost = 0, knownVariableNet = 0;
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
                var price = billable * ledger.Rate(LocalDate(at));
                cost += price;
                var credit = eligible ? hour.EnergyValuePln * ExportSalesCalculator.DepositMultiplier : 0;
                if (credit is not { } effectiveCredit) continue;
                valued++;
                sold += effectiveCredit;
                knownVariableNet += price - effectiveCredit;
            }
            // Book each reporting month once, at its first local midnight, independent of meter coverage.
            decimal? fees = expected > 0 && ledger.FixedFee(LocalDate(start)).HasValue ? 0 : null;
            foreach (var posting in postings.Where(f => f.At >= start && f.At < end))
                fees = (fees ?? 0) + posting.Fee;
            return Make(start, end, expected, observed, valued, observed == 0 ? null : gross,
                observed == 0 ? null : purchased, observed == 0 ? null : cost,
                fees, valued == 0 ? null : sold,
                valued == 0 ? null : knownVariableNet + fees);
        }
    }

    private static EnergyBalanceBucket Combine(DateTimeOffset start, DateTimeOffset end, IReadOnlyList<EnergyBalanceBucket> buckets)
    {
        decimal? Sum(Func<EnergyBalanceBucket, decimal?> selector)
        {
            var values = buckets.Select(selector).Where(value => value.HasValue).ToArray();
            return values.Length == 0 ? null : values.Sum();
        }
        var missingRate = buckets.Any(row => row.MeasuredHours > 0 && row.PurchasePln is null);
        var missingFee = buckets.Any(row => row.ExpectedHours > 0 && row.FixedFeesPln is null);
        var knownNet = missingRate || missingFee ? null : Sum(row => row.KnownNetPln);
        if (knownNet.HasValue)
            knownNet += buckets.Where(row => !row.KnownNetPln.HasValue).Sum(row => row.FixedFeesPln ?? 0);
        return Make(start, end, buckets.Sum(row => row.ExpectedHours), buckets.Sum(row => row.MeasuredHours),
            buckets.Sum(row => row.ValuedHours), Sum(row => row.GrossImportKwh), Sum(row => row.PurchasedKwh),
            missingRate ? null : Sum(row => row.PurchasePln), missingFee ? null : Sum(row => row.FixedFeesPln),
            Sum(row => row.ExportCreditPln), knownNet);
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
