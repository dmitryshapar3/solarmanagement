using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeyeSolar.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace DeyeSolar.Web.Services;

public interface IGridInvoiceSource
{
    Task<IReadOnlyList<GridInvoice>> ReadAsync(CancellationToken ct);
}

/// <summary>Private, operator-entered period records. Installation settings edits never write this section.</summary>
internal sealed class GridInvoiceStore(IDbContextFactory<DeyeSolarDbContext> factory) : IGridInvoiceSource
{
    internal const string Section = "GridInvoices";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public async Task<IReadOnlyList<GridInvoice>> ReadAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var rows = await db.AppSettings.AsNoTracking().Where(s => s.Section == Section)
            .Select(s => new { s.Key, s.Value }).ToListAsync(ct);
        var invoices = new List<GridInvoice>(rows.Count);
        foreach (var row in rows)
        {
            var invoice = JsonSerializer.Deserialize<GridInvoice>(row.Value, Json);
            if (invoice is null || invoice.From.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) != row.Key)
                throw new InvalidDataException("Invoice key does not match the first local date.");
            invoices.Add(invoice);
        }
        GridInvoice.ValidatePeriods(invoices);
        return invoices;
    }
}
