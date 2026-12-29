using System.Text.Json;
using DeyeSolar.Domain.Models;
using DeyeSolar.Domain.Options;
using DeyeSolar.Domain.Services;
using DeyeSolar.Web.Data;
using DeyeSolar.Web.Services;
using DeyeSolar.Web.Tenancy;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace DeyeSolar.Web.Tests;

public sealed class GridInvoiceTests
{
    private const string Zone = "Europe/Warsaw";
    private static readonly GridPurchaseOptions Defaults = new() { MonthlyFeePln = 49m, PricePlnPerKwh = 2m };
    private static readonly GridInvoiceTariff Rates = new(31.50m, 5.28m, 13.36m, 23m,
        [.45180m, .24640m, .03320m, .00730m, .00300m]);
    private static readonly GridInvoice September = new(new(2026, 9, 24), new(2026, 10, 1), Zone);
    private static readonly GridInvoice October = new(new(2026, 10, 2), new(2026, 10, 31), Zone, Rates,
        ImportKwh: 362, GrossPln: 380.40m, DepositUsedPln: 2.36m);
    private static readonly GridInvoice November = new(new(2026, 11, 1), new(2026, 11, 30), Zone,
        Rates with { CapacityPln = 12.68m }, ImportKwh: 608, ExportKwh: 0, EnergyPln: 369.37m,
        DistributionPln: 242.84m, GrossPln: 612.21m, DepositUsedPln: 9.59m);
    private static readonly GridInvoice[] Bills = [November, September, October];

    [Fact]
    public void SupplierRoundsEachNetLineAndVatSeparatelyFromTheInverterEstimate()
    {
        Assert.Equal(.912291m, Rates.PricePlnPerKwh);
        Assert.Equal([201.17m,109.72m,14.78m,3.25m,1.34m], Rates.VariableLines(362));
        Assert.Equal([337.87m,184.27m,24.83m,5.46m,2.24m], Rates.VariableLines(608));
        Assert.Equal(330.26m, October.VariablePln);
        Assert.Equal(330.25m, decimal.Round(362 * Rates.PricePlnPerKwh, 2));
        Assert.Equal(554.67m, November.VariablePln);
        Assert.Equal(369.37m, Rates.VariableLines(608)[0] + November.Tariff!.TradingPln);
        Assert.Equal(242.84m, Rates.VariableLines(608).Skip(1).Sum() + November.Tariff.CapacityPln + November.Tariff.NetworkPln);
        Assert.Equal(378.04m, October.DuePln);
        Assert.Equal(602.62m, November.DuePln);
        Assert.Null(September.DuePln);
    }

    [Theory]
    [InlineData(9, 24, 192, 49, false)]
    [InlineData(10, 2, 721, 50.14, true)]
    [InlineData(11, 1, 720, 57.54, true)]
    [InlineData(12, 1, 744, 49, false)]
    [InlineData(1, 1, 744, 49, false)]
    public async Task MonthlyServicePreservesRealWarsawBoundariesAndNeverProjectsAVerifiedFeeForward(
        int month, int firstDay, int hours, decimal fixedFee, bool verified)
    {
        var date = new DateOnly(month == 1 ? 2027 : 2026, month, 1);
        var result = await Service().ReadAsync(new(ExportSalesPeriod.Month, date), default);
        Assert.Equal(ExportSalesPeriod.Month, result.Sales.Request.Period);
        Assert.Equal(firstDay, TimeZoneInfo.ConvertTime(result.Total.Start, TimeZoneInfo.FindSystemTimeZoneById(Zone)).Day);
        Assert.Equal(hours, result.Total.ExpectedHours);
        Assert.Equal(fixedFee, result.Total.FixedFeesPln);
        Assert.Equal(fixedFee, result.Buckets[0].FixedFeesPln);
        Assert.All(result.Buckets.Skip(1), b => Assert.Equal(0, b.FixedFeesPln));
        Assert.Equal(verified, result.TariffVerified);
        Assert.Equal(verified, result.Invoice != null);
        Assert.Equal(verified ? .912291m : 2m, result.Tariff.PricePlnPerKwh);
    }

    [Fact]
    public async Task DailyDisplayAndMixedPeriodDoNotDuplicateFeesOrApplyTodaysRatesToOldReadings()
    {
        var service = Service();
        var lastDay = await service.ReadAsync(new(ExportSalesPeriod.Day, September.Through), default);
        Assert.Equal(0, lastDay.Total.FixedFeesPln);
        var day = await service.ReadAsync(new(ExportSalesPeriod.Day, November.From.AddDays(1)), default);
        Assert.Equal(57.54m, day.FixedFeesDisplayPln);
        Assert.Equal(0, day.Total.FixedFeesPln);
        Assert.Null(day.Invoice);
        var through = new DateOnly(2026, 12, 1);
        var mixed = await service.ReadAsync(new(ExportSalesPeriod.Custom, October.From, October.From, through), default);
        Assert.Equal(50.14m + 57.54m + 49m, mixed.Total.FixedFeesPln);
        Assert.Equal(1441 * .912291m + 24 * 2m, mixed.Total.PurchasePln);
        Assert.False(mixed.TariffVerified);
        Assert.Null(mixed.Invoice);
    }

    [Fact]
    public void DuplicateAndMissingHoursCannotCreateACompleteOrArtificiallyReconciledBill()
    {
        var source = Source(new(ExportSalesPeriod.Month, November.From));
        var hours = source.Hours!.Take(668).ToList();
        hours.Add(hours[0]);
        hours.Add(hours[1] with { ImportKwh = 3 });
        hours[2] = hours[2] with { ObservedSeconds = 3599 };
        hours[3] = hours[3] with { EnergyValuePln = 0.14m };
        var result = EnergyBalanceCalculator.Calculate(source with { Hours = hours }, Defaults, Bills);
        Assert.Equal(666, result.Total.MeasuredHours);
        Assert.Equal(666, result.Total.ValuedHours);
        Assert.Equal(666m, result.Total.PurchasedKwh);
        Assert.Equal(-58m, result.ImportDifferenceKwh);
        Assert.Equal(.14m * 1.23m, result.Total.ExportCreditPln);
        Assert.Equal(666 * .912291m + 57.54m - .14m * 1.23m, result.Total.KnownNetPln);
        Assert.Null(result.Total.NetPln);
        Assert.Equal(602.62m, result.Invoice!.DuePln);
        Assert.Equal(54 * 3600, result.Coverage.MissingSeconds);
    }

    [Fact]
    public void ReconciliationSeparatesUnpricedEvidenceFromDepositsAndRoundsOnlyAtDisplay()
    {
        var source = Source(new(ExportSalesPeriod.Month, November.From));
        // Synthetic hourly totals. An hour with net export cannot offset another hour's import.
        var hours = source.Hours!.Select((hour, i) => i switch
        {
            0 => hour with { ImportKwh = .8m, ExportKwh = .4m },
            1 => hour with { ImportKwh = 0, ExportKwh = .2m, CreditedExportKwh = .2m, EnergyValuePln = .1389m },
            2 => hour with { ImportKwh = 1.0647m },
            < 557 => hour,
            < 666 => hour with { ImportKwh = 0 },
            _ => new ExportSaleHour(hour.Start, null, null, null, null, i == 666 ? 3255 : 3230, null)
                { PartialImportKwh = i == 666 ? 1.87501m : .85m, PartialExportKwh = 0 }
        }).ToArray();
        var result = EnergyBalanceCalculator.Calculate(source with { Hours = hours }, Defaults, Bills);
        Assert.Equal(666, result.Total.ValuedHours);
        Assert.Null(result.Total.NetPln);
        Assert.Equal(555.4647m, result.Total.PurchasedKwh);
        Assert.Equal(52.5353m, result.ImportDifferenceKwh);
        Assert.Equal(19955, result.Coverage.MissingSeconds);
        Assert.Equal(46.92501m, result.Coverage.PartialImportKwh);
        Assert.Equal(5.61029m, result.DifferenceAfterPartialImportKwh);
        Assert.Equal(47.92m, decimal.Round(result.GrossDifferencePln!.Value, 2));
        Assert.Equal(564.11m, decimal.Round(result.Total.KnownNetPln!.Value, 2));
        Assert.Equal(602.62m, result.Invoice!.DuePln);
        hours[^1] = hours[^1] with { PartialExportKwh = .025m };
        var ambiguous = EnergyBalanceCalculator.Calculate(source with { Hours = hours }, Defaults, Bills);
        Assert.Null(ambiguous.DifferenceAfterPartialImportKwh);
        Assert.Equal(result.Total, ambiguous.Total);
    }

    [Fact]
    public void RejectsOverlapsInvalidLinesAndMismatchedTimeZones()
    {
        Assert.Throws<ArgumentException>(() => GridInvoice.ValidatePeriods([October, October]));
        Assert.Throws<ArgumentException>(() => GridInvoice.ValidatePeriods([November with { GrossPln = 1 }]));
        Assert.Throws<ArgumentException>(() => GridInvoice.ValidatePeriods([October with { DepositUsedPln = -1 }]));
        Assert.Throws<ArgumentException>(() => GridInvoice.ValidatePeriods([October with { Tariff = Rates with { CapacityPln = -2 } }]));
        var utc = Source(new(ExportSalesPeriod.Month, November.From), "UTC");
        var result = EnergyBalanceCalculator.Calculate(utc, Defaults, Bills);
        Assert.Null(result.Invoice);
        Assert.Equal(49m, result.Total.FixedFeesPln);
    }

    [Fact]
    public async Task StoredPeriodsArePrivateToOneInstallationAndIndependentOfEditableSettings()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        connection.CreateCollation("Latin1_General_100_BIN2", string.CompareOrdinal);
        var opts = new DbContextOptionsBuilder<DeyeSolarDbContext>().UseSqlite(connection).Options;
        var owner = new TenantDbContextFactory(opts, "first");
        var other = new TenantDbContextFactory(opts, "second");
        await using var db = owner.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        db.Installations.AddRange(new Installation { Id = "first" }, new Installation { Id = "second" });
        db.AppSettings.Add(new() { Section = GridInvoiceStore.Section, Key = "2026-11-01",
            Value = JsonSerializer.Serialize(November, JsonSerializerOptions.Web) });
        await db.SaveChangesAsync();
        var stored = Assert.Single(await new GridInvoiceStore(owner).ReadAsync(default));
        Assert.Equal(602.62m, stored.DuePln);
        Assert.Equal(57.54m, stored.Tariff!.FixedFeesPln);
        Assert.Empty(await new GridInvoiceStore(other).ReadAsync(default));
        Assert.False(TenantRuntimeOptions.KnownSetting(GridInvoiceStore.Section, "2026-11-01"));
    }

    private static EnergyBalanceService Service() => new(new Sales(), new FixedOptionsMonitor<GridPurchaseOptions>(Defaults),
        new Store(), new FixedOptionsMonitor<SolarSalesOptions>(new() { TimeZoneId = Zone }));
    private sealed class Store : IGridInvoiceSource
    {
        public Task<IReadOnlyList<GridInvoice>> ReadAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<GridInvoice>>(Bills);
    }
    private sealed class Sales : IExportSalesService
    {
        public Task<ExportSalesResult> ReadAsync(ExportSalesRequest request, CancellationToken ct) => Task.FromResult(Source(request));
    }
    private static ExportSalesResult Source(ExportSalesRequest request, string zone = Zone)
    {
        var now = new DateTimeOffset(2027, 3, 1, 0, 0, 0, TimeSpan.Zero);
        var config = new SolarSalesOptions { TimeZoneId = zone };
        var range = ExportSalesRange.Create(request, config, now, includePreContractGrid: true);
        var hours = Enumerable.Range(0, (int)(range.End - range.Start).TotalHours)
            .Select(i => new ExportSaleHour(range.Start.AddHours(i), 0, 1, 0, 0, 3600, null)).ToArray();
        var buckets = ExportSalesRange.Buckets(request, range.Start, range.End, zone)
            .Select(b => ExportSalesCalculator.Aggregate(b.Start, b.End, hours)).ToArray();
        return new(request, range.Today, config.ContractStartDate, zone, range.Start, range.End, buckets,
            null, null, null, null, 0, 0, 0, UpdatedAt: now) { Hours = hours };
    }
}
