using DeyeSolar.Domain.Options;
using DeyeSolar.Domain.Services;

namespace DeyeSolar.Web.Services;

/// <summary>One lookup per local date. An invoice expires at the end of its own inclusive period.</summary>
internal sealed class GridSettlementCalendar(IReadOnlyList<GridInvoice> periods, string timeZoneId,
    GridPurchaseOptions estimates)
{
    private readonly GridInvoice[] _periods = periods.Where(i => i.TimeZoneId == timeZoneId).ToArray();
    private readonly Dictionary<DateOnly, GridInvoice?> _days = [];

    public GridInvoice? At(DateOnly date)
    {
        if (!_days.TryGetValue(date, out var invoice))
            _days[date] = invoice = _periods.SingleOrDefault(i => i.Contains(date));
        return invoice;
    }

    public decimal? Rate(DateOnly date) => At(date)?.Tariff?.PricePlnPerKwh ?? estimates.PricePlnPerKwh;
    public decimal? FixedFee(DateOnly date) => At(date)?.Tariff?.FixedFeesPln ?? estimates.MonthlyFeePln;

    public bool Verified(DateOnly first, DateOnly last)
    {
        for (var day = first; day <= last; day = day.AddDays(1))
            if (At(day)?.Tariff is null) return false;
        return true;
    }

    public IEnumerable<(DateOnly Date, decimal? Fee)> Fees(DateOnly first, DateOnly last)
    {
        foreach (var period in _periods.Where(i => i.From >= first && i.From <= last))
            yield return (period.From, FixedFee(period.From));

        // A short first invoice or a shifted start replaces that month's default posting.
        // In particular, day one can still belong to the previous supplier period.
        var startDay = estimates.GetReportingMonthStartDay();
        for (var month = new DateOnly(first.Year, first.Month, 1); month <= last; month = month.AddMonths(1))
        {
            var date = ReportingMonthRange.ForAnchor(month, startDay).First;
            if (date >= first && date <= last && At(date) is null
                && !_periods.Any(i => i.From.Year == month.Year && i.From.Month == month.Month))
                yield return (date, estimates.MonthlyFeePln);
        }
    }
}
