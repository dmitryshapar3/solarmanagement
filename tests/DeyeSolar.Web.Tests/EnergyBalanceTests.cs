using DeyeSolar.Domain.Models;
using DeyeSolar.Domain.Options;
using DeyeSolar.Domain.Services;
using DeyeSolar.Web.Services;

namespace DeyeSolar.Web.Tests;

public sealed class EnergyBalanceTests
{
    private static readonly GridPurchaseOptions Tariff = new() { MonthlyFeePln = 31m, PricePlnPerKwh = 2m };
    private static readonly DateOnly October = new(2026, 10, 1);
    private static readonly DateTimeOffset Start = new(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void NetsWithinHoursAndSubtractsValueNotExportedKilowattHours()
    {
        var row = EnergyBalanceCalculator.Calculate(Source(Start, Start.AddHours(2),
            [Hour(Start, 4.3m, 1.7m, 0), Hour(Start.AddHours(1), 0.1m, 3.1m, 2)]), Tariff).Total;
        Assert.Equal(4.4m, row.GrossImportKwh);
        Assert.Equal(2.6m, row.PurchasedKwh);
        Assert.Equal(5.2m, row.PurchasePln);
        Assert.Equal(2.46m, row.ExportCreditPln);
        Assert.Equal(5.2m + 31m - 2.46m, row.NetPln!.Value, 12);
    }

    [Fact]
    public void MissingPriceAndDataAreNotZeroAndDoNotPolluteLikeForLikeSubtotal()
    {
        var row = EnergyBalanceCalculator.Calculate(Source(Start, Start.AddHours(3),
            [Hour(Start.AddHours(1), 2, 0, 0), Hour(Start.AddHours(2), 0, 1, null)]), Tariff).Total;
        Assert.True(row.IsPartial);
        Assert.Equal(3, row.ExpectedHours);
        Assert.Equal(2, row.MeasuredHours);
        Assert.Equal(1, row.ValuedHours);
        Assert.Equal(4m, row.PurchasePln);
        Assert.Equal(0m, row.ExportCreditPln);
        Assert.Equal(31m, row.FixedFeesPln);
        Assert.Null(row.NetPln);
        Assert.Equal(35m, row.KnownNetPln);
    }

    [Fact]
    public void VerifiedZeroIsDistinctFromMissingTariffAndNoReadings()
    {
        var source = Source(Start, Start.AddHours(1), [Hour(Start, 0, 0, 0)]);
        Assert.Equal(0m, EnergyBalanceCalculator.Calculate(source, new() { MonthlyFeePln = 0, PricePlnPerKwh = 0 }).Total.NetPln);
        var unknown = EnergyBalanceCalculator.Calculate(source, new()).Total;
        Assert.Null(unknown.NetPln);
        Assert.Equal(0m, unknown.PurchasedKwh);
        Assert.Null(unknown.PurchasePln);
        var empty = EnergyBalanceCalculator.Calculate(source with { Hours = [] }, Tariff).Total;
        Assert.Null(empty.PurchasedKwh);
        Assert.Null(empty.ExportCreditPln);
        Assert.Null(empty.NetPln);
        Assert.NotNull(empty.FixedFeesPln);
    }

    [Fact]
    public void BeforeExportContractUsesGrossImportAndNoCredit()
    {
        var source = Source(Start, Start.AddHours(1), [Hour(Start, 2, 1, 4)]) with { ContractStartDate = October.AddDays(1) };
        var row = EnergyBalanceCalculator.Calculate(source, Tariff).Total;
        Assert.Equal(2m, row.PurchasedKwh);
        Assert.Equal(0m, row.ExportCreditPln);
        Assert.Equal(1, row.ValuedHours);
    }

    [Fact]
    public void DSTRepeatedHourKeepsDistinctMeterDataWithoutRepeatingMonthlyFee()
    {
        var first = new DateTimeOffset(2026, 10, 24, 22, 0, 0, TimeSpan.Zero);
        var day = Source(first, first.AddHours(25), Enumerable.Range(0, 25).Select(n => Hour(first.AddHours(n), 1, 0, 0)).ToArray())
            with { TimeZoneId = "Europe/Warsaw" };
        var result = EnergyBalanceCalculator.Calculate(day, Tariff);
        Assert.Equal(25, result.Total.ExpectedHours);
        Assert.Equal(25m, result.Total.PurchasedKwh);
        Assert.Equal(0m, result.Total.FixedFeesPln);
        Assert.Equal(31m, result.FixedFeesDisplayPln);
        Assert.Equal(0m, result.Buckets[0].FixedFeesPln);
        Assert.All(result.Buckets.Skip(1), bucket => Assert.Equal(0m, bucket.FixedFeesPln));
        var repeated = result.Buckets.Where(bucket => TimeZoneInfo.ConvertTime(bucket.Start,
            TimeZoneInfo.FindSystemTimeZoneById(day.TimeZoneId)).Hour == 2).ToArray();
        Assert.Equal(2, repeated.Length);
        Assert.NotEqual(repeated[0].Start, repeated[1].Start);
    }

    [Fact]
    public void FixedFeeUsesConfiguredReportingBoundaryRatherThanCalendarMonth()
    {
        var first = new DateTimeOffset(2026, 10, 30, 23, 0, 0, TimeSpan.Zero);
        var source = Source(first, first.AddDays(30), []) with
        {
            Request = new(ExportSalesPeriod.Month, new DateOnly(2026, 11, 1)),
            TimeZoneId = "Europe/Warsaw", UpdatedAt = first.AddDays(1).AddHours(12).AddMinutes(59),
            Buckets = Enumerable.Range(0, 30).Select(i => ExportSalesCalculator.Aggregate(first.AddDays(i), first.AddDays(i + 1), [])).ToArray()
        };
        var result = EnergyBalanceCalculator.Calculate(source, Tariff with { ReportingMonthStartDay = 31 });
        Assert.Equal(36, result.Total.ExpectedHours);
        Assert.Equal(31m, result.Total.FixedFeesPln);
        Assert.Equal(31m, result.Buckets[0].FixedFeesPln);
        Assert.Equal(0m, result.Buckets[1].FixedFeesPln);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void FullFeePostsImmediatelyAtLocalMidnightWithoutReadings(int minutes)
    {
        var midnight = new DateTimeOffset(2026, 9, 30, 22, 0, 0, TimeSpan.Zero);
        var source = Source(midnight, midnight.AddDays(1), []) with
        { TimeZoneId = "Europe/Warsaw", UpdatedAt = midnight.AddMinutes(minutes) };
        var result = EnergyBalanceCalculator.Calculate(source, Tariff);
        Assert.Equal(0, result.Total.ExpectedHours);
        Assert.Equal(31m, result.Total.FixedFeesPln);
        Assert.Equal(31m, result.FixedFeesDisplayPln);
        Assert.Equal(31m, result.Buckets[0].FixedFeesPln);
        Assert.All(result.Buckets.Skip(1), bucket => Assert.Null(bucket.FixedFeesPln));
        Assert.Null(result.Total.NetPln);
        Assert.Null(result.Total.KnownNetPln);
        Assert.Null(EnergyBalanceCalculator.Calculate(source with { UpdatedAt = midnight.AddTicks(-1) }, Tariff).Total.FixedFeesPln);
    }

    [Fact]
    public void SpringDstWeekDoesNotPostNextMonthsFeeBeforeItsBoundary()
    {
        var start = new DateTimeOffset(2026, 3, 25, 23, 0, 0, TimeSpan.Zero);
        DateTimeOffset Day(int day) => start.AddDays(day).AddHours(day > 3 ? -1 : 0);
        var source = Source(start, Day(7), [Hour(Day(3).AddHours(1), 2, 0, 0)]) with
        {
            Request = new(ExportSalesPeriod.Week, new DateOnly(2026, 4, 1)),
            TimeZoneId = "Europe/Warsaw", UpdatedAt = Day(5).AddMinutes(1),
            Buckets = Enumerable.Range(0, 7).Select(i => ExportSalesCalculator.Aggregate(Day(i), Day(i + 1), [])).ToArray()
        };
        var result = EnergyBalanceCalculator.Calculate(source, Tariff);
        Assert.Equal(23, result.Buckets[3].ExpectedHours);
        Assert.Equal(0m, result.Buckets[3].FixedFeesPln);
        Assert.Equal(0m, result.Total.FixedFeesPln);
        Assert.Equal(4m, result.Total.KnownNetPln);
        Assert.Null(result.Total.NetPln);
        Assert.Null(result.Buckets[6].FixedFeesPln);
    }

    [Fact]
    public void ExportCanProduceNegativeModelBalanceWithoutCreatingAPayout()
    {
        var row = EnergyBalanceCalculator.Calculate(Source(Start, Start.AddHours(1),
            [Hour(Start, 0, 5, 60)]), Tariff).Total;
        Assert.Equal(0m, row.PurchasedKwh);
        Assert.True(row.NetPln < 0);
    }

    [Fact]
    public void SignedGridCalculatorSplitsZeroCrossingsAndDoesNotInventMissingImport()
    {
        var samples = Enumerable.Range(0, 7).Select(n => new ExportGridSample(Start.AddMinutes(n * 10), (3 - n) * 1000)).ToArray();
        var integrated = ExportSalesCalculator.CalculateHour(Start, samples, []);
        Assert.Equal(.75m, integrated.ImportKwh);
        Assert.Equal(.75m, integrated.ExportKwh);
        Assert.Equal(0m, EnergyBalanceCalculator.Calculate(Source(Start, Start.AddHours(1), [integrated]), Tariff).Total.PurchasedKwh);
        var gapped = ExportSalesCalculator.CalculateHour(Start, samples.Where(s => s.Timestamp != Start.AddMinutes(20)).ToArray(), []);
        Assert.Null(EnergyBalanceCalculator.Calculate(Source(Start, Start.AddHours(1), [gapped]), Tariff).Total.PurchasedKwh);
    }

    private static ExportSaleHour Hour(DateTimeOffset utc, decimal import, decimal export, decimal? credit)
        => new(utc, export, import, Math.Max(0, export - import), credit, 3600, null);

    private static ExportSalesResult Source(DateTimeOffset start, DateTimeOffset end, IReadOnlyList<ExportSaleHour> hours)
    {
        var buckets = Enumerable.Range(0, (int)(end - start).TotalHours).Select(offset =>
            ExportSalesCalculator.Aggregate(start.AddHours(offset), start.AddHours(offset + 1), hours)).ToArray();
        return new(new(ExportSalesPeriod.Day, October), October, October, "UTC", start, end, buckets,
            null, null, null, null, 0, 0, 0, UpdatedAt: end) { Hours = hours };
    }
}
