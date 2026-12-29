using DeyeSolar.Domain.Models;

namespace DeyeSolar.Web.Services;

/// <summary>Unpriced evidence. There is no hourly netting until the entire hour is covered.</summary>
public sealed record GridCoverage(int MissingSeconds, decimal? PartialImportKwh, decimal? PartialExportKwh)
{
    internal static Dictionary<DateTimeOffset, ExportSaleHour> UniqueHours(IEnumerable<ExportSaleHour> hours) =>
        hours.GroupBy(h => h.Start).Where(g => g.All(h => h == g.First()))
            .Select(g => g.First()).Where(h => h.ObservedSeconds is >= 0 and <= 3600 &&
                (h.ObservedSeconds == 3600 || h.ImportKwh is null && h.ExportKwh is null))
            .ToDictionary(h => h.Start);

    public static GridCoverage From(IReadOnlyList<ExportSaleHour> hours, DateTimeOffset start, int expectedHours)
        => From(UniqueHours(hours), start, expectedHours);

    internal static GridCoverage From(IReadOnlyDictionary<DateTimeOffset, ExportSaleHour> hours, DateTimeOffset start, int expectedHours)
    {
        var end = start.AddHours(expectedHours);
        var missing = expectedHours * 3600;
        decimal? import = null, export = null;
        for (var at = start; at < end; at = at.AddHours(1))
        {
            if (!hours.TryGetValue(at, out var hour)) continue;
            missing -= hour.ObservedSeconds;
            if (hour.ImportKwh.HasValue || hour.ExportKwh.HasValue) continue;
            if (hour.PartialImportKwh is { } incoming) import = (import ?? 0) + incoming;
            if (hour.PartialExportKwh is { } outgoing) export = (export ?? 0) + outgoing;
        }
        return new(missing, import, export);
    }
}
