using System.Globalization;
using DeyeSolar.Domain.Options;
using DeyeSolar.Domain.Services;
using DeyeSolar.Web.Services;
using Microsoft.Extensions.Options;

namespace DeyeSolar.Web.Api;

public static class ExportSalesApi
{
    public static void MapExportSalesApi(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/sales", async (HttpContext context, IExportSalesService service, CancellationToken ct) =>
        {
            var query = context.Request.Query;
            try
            {
                var request = ParseRequest(context);
                return Results.Ok(query["details"] == "true" ? await service.ReadDetailsAsync(request, ct) : await service.ReadAsync(request, ct));
            }
            catch (ArgumentException) { return Results.BadRequest(new { error = "Choose a valid sales date range." }); }
        }).RequireAuthorization(ApiAuthorization.AuthenticatedUser);
    }

    internal static ExportSalesRequest ParseRequest(HttpContext context)
    {
        var query = context.Request.Query;
        if (!Enum.TryParse<ExportSalesPeriod>(query["period"].ToString(), true, out var period) || !Enum.IsDefined(period))
            throw new ArgumentException("Choose a valid sales period and date.");
        DateOnly date;
        if (!query.ContainsKey("date") && period == ExportSalesPeriod.Month)
        {
            var clock = context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
            var sales = context.RequestServices.GetService<IOptionsMonitor<SolarSalesOptions>>()?.CurrentValue;
            var reporting = context.RequestServices.GetService<IOptionsMonitor<GridPurchaseOptions>>()?.CurrentValue;
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(),
                TimeZoneInfo.FindSystemTimeZoneById(sales?.TimeZoneId ?? "Europe/Warsaw")).DateTime);
            date = ReportingMonthRange.AnchorContaining(today, reporting?.GetReportingMonthStartDay() ?? 1);
        }
        else date = ParseDate(query["date"]);
        return new(period, date, OptionalDate("from"), OptionalDate("through"))
        {
            AllowFuture = string.Equals(query["includeUpcoming"], "true", StringComparison.OrdinalIgnoreCase)
        };

        DateOnly? OptionalDate(string name) => query.ContainsKey(name) ? ParseDate(query[name]) : null;
    }

    private static DateOnly ParseDate(string? value) => DateOnly.TryParseExact(value, "yyyy-MM-dd",
        CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date
        : throw new ArgumentException("Choose a valid sales period and date.");
}
