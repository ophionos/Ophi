using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Ophi.Api.Common.Extensions;
using Ophi.Domain.Enums;
using Ophi.Infrastructure.Persistence;

namespace Ophi.Api.Features.Products;

public static class ExportProducts
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public static void MapExportProductsEndpoint(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/v1/products/export", async (string? format, HttpContext context, OphiDbContext dbContext, CancellationToken ct) =>
        {
            var userId = context.User.GetUserId();
            var outputFormat = format?.ToLowerInvariant() ?? "csv";

            var products = await dbContext.Products
                .Where(p => p.UserId == userId && p.Status == ProductStatus.Active)
                .Include(p => p.ProductUrls)
                .Include(p => p.ProductTags).ThenInclude(pt => pt.Tag)
                .Include(p => p.Alerts.Where(a => a.IsActive))
                .OrderBy(p => p.Name)
                .ToListAsync(ct);

            // Get lowest prices from price history
            var productIds = products.Select(p => p.Id).ToList();
            // Per currency: history can hold other currencies than the product's current one.
            var lowestPrices = (await dbContext.PricePoints
                    .Where(pp => productIds.Contains(pp.ProductId))
                    .GroupBy(pp => new { pp.ProductId, pp.Currency })
                    .Select(g => new { g.Key.ProductId, g.Key.Currency, LowestPrice = g.Min(pp => pp.Price) })
                    .ToListAsync(ct))
                .ToDictionary(x => (x.ProductId, x.Currency), x => (decimal?)x.LowestPrice);

            var rows = products.Select(p => new ExportRow(
                p.Name,
                string.Join(" | ", p.ProductUrls.OrderBy(u => u.CreatedAt).ThenBy(u => u.Id).Select(u => u.Url)),
                p.CurrentPrice,
                lowestPrices.GetValueOrDefault((p.Id, p.Currency)),
                // The importer reads target_price as "below this, in the row's currency".
                p.Alerts.FirstOrDefault(a => a.Condition == AlertCondition.Below && !a.HasCurrencyMismatch(p.Currency))?.TargetPrice,
                p.Currency,
                string.Join(", ", p.ProductTags.Select(pt => pt.Tag.Name)),
                p.ProductUrls.Max(u => u.LastCheckedAt)
            )).ToList();

            if (outputFormat == "json")
            {
                return Results.Json(rows, JsonOptions);
            }

            // CSV
            var sb = new StringBuilder();
            sb.AppendLine("name,url,current_price,lowest_price,target_price,currency,tags,last_checked");
            foreach (var row in rows)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"{Escape(NeutraliseText(row.Name))},{Escape(row.Url)},{row.CurrentPrice},{row.LowestPrice},{row.TargetPrice},{row.Currency},{Escape(NeutraliseText(row.Tags))},{row.LastChecked:O}");
            }

            return Results.Text(sb.ToString(), "text/csv", Encoding.UTF8);
        })
        .WithName("ExportProducts")
        .WithTags("Products")
        .WithSummary("Export products as CSV or JSON")
        .WithDescription("Exports all active products. Pass ?format=json for JSON, defaults to CSV.")
        .Produces<string>(200)
        .RequireAuthorization();
    }

    internal record ExportRow(
        string Name,
        string Url,
        decimal? CurrentPrice,
        decimal? LowestPrice,
        decimal? TargetPrice,
        string Currency,
        string Tags,
        DateTime? LastChecked);

    // A spreadsheet runs a cell starting with one of these as a formula, and product names come from
    // merchant pages. Text cells only: never numbers or URLs.
    private const string FormulaStarts = "=+-@\t\r";

    private static string NeutraliseText(string value) =>
        value.Length > 0 && FormulaStarts.Contains(value[0]) ? "'" + value : value;

    /// <summary>Undoes <see cref="NeutraliseText"/> on import.</summary>
    internal static string? RestoreText(string? value) =>
        value is ['\'', var next, ..] && FormulaStarts.Contains(next) ? value[1..] : value;

    private static string Escape(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        if (value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
            return $"\"{value.Replace("\"", "\"\"")}\"";
        return value;
    }
}
