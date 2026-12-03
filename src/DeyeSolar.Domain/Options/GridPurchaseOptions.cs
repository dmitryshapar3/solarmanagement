namespace DeyeSolar.Domain.Options;

/// <summary>Installation-specific gross rates; null means that a tariff has not been supplied.</summary>
public sealed record GridPurchaseOptions
{
    public const string Section = "GridPurchase";
    public const decimal MaximumMonthlyFee = 100000m;
    public const decimal MaximumUnitPrice = 1000m;
    public decimal? MonthlyFeePln { get; set; }
    public decimal? PricePlnPerKwh { get; set; }

    // Nullable only for compatibility with callers which submit the two original fields.
    public int? ReportingMonthStartDay { get; set; }
    public int GetReportingMonthStartDay() => ReportingMonthStartDay is >= 1 and <= 31 ? ReportingMonthStartDay.Value : 1;
    public bool HasValidReportingMonthStartDay() => ReportingMonthStartDay is null or (>= 1 and <= 31);

    public bool IsValid() => InRange(MonthlyFeePln, MaximumMonthlyFee, 2)
        && InRange(PricePlnPerKwh, MaximumUnitPrice, 6);
    public static bool InRange(decimal? value, decimal maximum, int precision)
        => value is null || value.Value >= 0 && value.Value <= maximum && decimal.Round(value.Value, precision) == value.Value;
}
