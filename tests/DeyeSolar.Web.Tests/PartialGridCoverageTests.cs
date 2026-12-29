using DeyeSolar.Domain.Models;
using DeyeSolar.Domain.Services;
using DeyeSolar.Web.Services;

namespace DeyeSolar.Web.Tests;

public sealed class PartialGridCoverageTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 1, 22, 0, 0, TimeSpan.Zero);

    [Fact]
    public void GapAcrossMidnightExcludesTwoHoursButPreservesEvidenceOnEachSide()
    {
        var points = Enumerable.Range(0, 25).Where(i => i != 12)
            .Select(i => new ExportGridSample(Start.AddMinutes(i * 5).AddSeconds(i >= 13 ? 10 : 0), 1800)).ToArray();
        var first = ExportSalesCalculator.CalculateHour(Start, points, []);
        var second = ExportSalesCalculator.CalculateHour(Start.AddHours(1), points, []);
        var evidence = GridCoverage.From([first, second, first], Start, 2);

        Assert.Equal(610, evidence.MissingSeconds);
        Assert.Equal(3.295m, evidence.PartialImportKwh);
        Assert.Equal(0m, evidence.PartialExportKwh);
        Assert.Null(first.ImportKwh);
        Assert.Null(second.ImportKwh);
        Assert.Null(first.EnergyValuePln);
        Assert.Null(second.CreditedExportKwh);
    }

    [Fact]
    public void EmptyHoursAreUnknownAndCompleteHoursAreExcludedFromTheDiagnostic()
    {
        var full = ExportSalesCalculator.CalculateHour(Start,
            Enumerable.Range(0, 7).Select(i => new ExportGridSample(Start.AddMinutes(i * 10), 1000)).ToArray(), []);
        var empty = ExportSalesCalculator.CalculateHour(Start.AddHours(1), [], []);
        var coverage = GridCoverage.From([full, empty], Start, 3);
        Assert.Equal(7200, coverage.MissingSeconds);
        Assert.Null(coverage.PartialImportKwh);
        Assert.Null(coverage.PartialExportKwh);
    }

    [Fact]
    public void SignsAreIntegratedSeparatelyAndConflictingEvidenceIsRejected()
    {
        var sample = ExportSalesCalculator.CalculateHour(Start, [new(Start, 1200), new(Start.AddMinutes(10), -1200)], []);
        var measured = GridCoverage.From([sample], Start, 1);
        Assert.Equal(.05m, measured.PartialImportKwh);
        Assert.Equal(.05m, measured.PartialExportKwh);
        var conflict = GridCoverage.From([sample, sample with { ObservedSeconds = 1200 }], Start, 1);
        Assert.Null(conflict.PartialImportKwh);
        Assert.Equal(3600, conflict.MissingSeconds);
    }
}
