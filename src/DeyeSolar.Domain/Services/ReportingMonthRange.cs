namespace DeyeSolar.Domain.Services;

/// <summary>A reporting month is labelled by the calendar month in which it starts.
/// Calendar dates are local to the consumer; timezone conversion happens at data boundaries.</summary>
public static class ReportingMonthRange
{
    public static (DateOnly First, DateOnly Last) ForAnchor(DateOnly anchor, int startDay)
    {
        if (startDay is < 1 or > 31) throw new ArgumentOutOfRangeException(nameof(startDay));
        var month = new DateOnly(anchor.Year, anchor.Month, 1);
        var next = month.AddMonths(1);
        // Clamp each month's start independently so adjacent reporting periods share one
        // boundary and the preferred day is restored after short months.
        return (InMonth(month, startDay), InMonth(next, startDay).AddDays(-1));
    }

    public static DateOnly AnchorContaining(DateOnly date, int startDay)
    {
        if (startDay is < 1 or > 31) throw new ArgumentOutOfRangeException(nameof(startDay));
        var month = new DateOnly(date.Year, date.Month, 1);
        return date < InMonth(month, startDay) ? month.AddMonths(-1) : month;
    }

    private static DateOnly InMonth(DateOnly month, int day)
        => new(month.Year, month.Month, Math.Min(day, DateTime.DaysInMonth(month.Year, month.Month)));
}
