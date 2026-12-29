using DeyeSolar.Domain.Options;

namespace DeyeSolar.Web.Services;

/// <summary>Fixed components include VAT. Variable prices are net per kWh, one per supplier line.</summary>
public sealed record GridInvoiceTariff(decimal TradingPln, decimal CapacityPln, decimal NetworkPln,
    decimal VatPercent, IReadOnlyList<decimal> NetRates)
{
    public decimal FixedFeesPln => TradingPln + CapacityPln + NetworkPln;
    public decimal PricePlnPerKwh => NetRates.Sum() * (1 + VatPercent / 100m);

    public decimal[] VariableLines(decimal importKwh)
    {
        static decimal Money(decimal amount) => decimal.Round(amount, 2, MidpointRounding.AwayFromZero);
        return NetRates.Select(rate => Money(rate * importKwh))
            .Select(net => net + Money(net * VatPercent / 100m)).ToArray();
    }

    internal void Validate()
    {
        if (VatPercent is < 0 or > 100 || NetRates is not { Count: > 0 and <= 32 }
            || NetRates.Any(rate => rate is < 0 or > GridPurchaseOptions.MaximumUnitPrice)
            || new[] { TradingPln, CapacityPln, NetworkPln }.Any(v => !GridPurchaseOptions.InRange(v, GridPurchaseOptions.MaximumMonthlyFee, 2))
            || !new GridPurchaseOptions { MonthlyFeePln = FixedFeesPln, PricePlnPerKwh = PricePlnPerKwh }.IsValid())
            throw new ArgumentException("Invalid grid purchase components.");
    }
}

/// <summary>Inclusive local dates. A known boundary alone does not confirm prices, readings or a deposit.</summary>
public sealed record GridInvoice(DateOnly From, DateOnly Through, string TimeZoneId, GridInvoiceTariff? Tariff = null,
    decimal? ImportKwh = null, decimal? ExportKwh = null, decimal? EnergyPln = null, decimal? DistributionPln = null,
    decimal? GrossPln = null, decimal? DepositUsedPln = null, DateOnly? PaidOn = null)
{
    public decimal? VariablePln => GrossPln - Tariff?.FixedFeesPln;
    public decimal? DuePln => GrossPln - DepositUsedPln;
    public bool Contains(DateOnly date) => date >= From && date <= Through;

    public static void ValidatePeriods(IReadOnlyList<GridInvoice> invoices)
    {
        foreach (var group in invoices.GroupBy(i => i.TimeZoneId))
        {
            if (string.IsNullOrWhiteSpace(group.Key) || !TimeZoneInfo.TryFindSystemTimeZoneById(group.Key, out _))
                throw new ArgumentException("Invalid settlement time zone.");
            DateOnly? last = null;
            foreach (var i in group.OrderBy(i => i.From))
            {
                i.Tariff?.Validate();
                if (i.From.Year < 2000 || i.Through >= DateOnly.MaxValue || i.Through < i.From
                    || i.Through.DayNumber - i.From.DayNumber > 365 || i.From <= last
                    || i.ImportKwh is < 0 or > 1000000000 || i.ExportKwh is < 0 or > 1000000000
                    || new[] { i.GrossPln, i.DepositUsedPln, i.EnergyPln, i.DistributionPln }
                        .Any(v => !GridPurchaseOptions.InRange(v, 1000000000m, 2))
                    || i.DepositUsedPln > i.GrossPln || i.GrossPln < i.Tariff?.FixedFeesPln
                    || (i.DepositUsedPln.HasValue || i.PaidOn.HasValue) && !i.GrossPln.HasValue
                    || i.EnergyPln + i.DistributionPln is { } sum && sum != i.GrossPln)
                    throw new ArgumentException("Invalid or overlapping electricity invoices.");
                last = i.Through;
            }
        }
    }
}
