namespace DeyeSolar.Domain.Models;

public sealed record ExportSaleHour(DateTimeOffset Start, decimal? ExportKwh, decimal? ImportKwh,
    decimal? CreditedExportKwh, decimal? EnergyValuePln, int ObservedSeconds, decimal? AveragePricePlnPerKwh)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public decimal? MarketAveragePricePlnPerKwh { get; init; }

    // Display-only evidence from covered segments. Never a replacement for a complete billing hour.
    [System.Text.Json.Serialization.JsonIgnore]
    public decimal? PartialImportKwh { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public decimal? PartialExportKwh { get; init; }
}

public sealed record ExportSaleProgress(DateTimeOffset Start, DateTimeOffset? ObservedThrough,
    decimal? ExportKwh, decimal? CreditedExportKwh, decimal? EnergyValuePln,
    decimal? EstimatedDepositPln, int ObservedSeconds);

public sealed record ExportSaleBucket(DateTimeOffset Start, DateTimeOffset End, decimal? ExportKwh,
    decimal? CreditedExportKwh, decimal? EnergyValuePln, decimal? EstimatedDepositPln,
    int ExpectedHours, int ObservedHours, int ValuedHours);
