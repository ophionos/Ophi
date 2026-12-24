using Microsoft.EntityFrameworkCore;
using Ophi.Domain.Entities;
using Ophi.Domain.Enums;
using Ophi.Domain.Services;
using Ophi.Infrastructure.Persistence;

namespace Ophi.Api.Features.Products;

/// <summary>
/// Loads price history as <see cref="PriceSeries"/> input. Every read that shows or measures history goes
/// through it: points are written only when a price changes, so the rows of a window alone miss each price
/// that was set before it and still held.
/// </summary>
internal static class PriceSeriesLoader
{
    /// <summary>
    /// Per product, each URL's points since <paramref name="from"/> plus the price it held then.
    /// <paramref name="products"/> need their <see cref="Product.ProductUrls"/> loaded.
    /// </summary>
    public static async Task<Dictionary<Guid, List<PriceSeries.UrlSeries>>> LoadAsync(
        OphiDbContext dbContext, IReadOnlyCollection<Product> products, DateTime from, CancellationToken cancellationToken)
    {
        if (products.Count == 0) return [];

        var productIds = products.Select(p => p.Id).ToList();
        var points = await dbContext.PricePoints
            .AsNoTracking()
            .Where(pp => productIds.Contains(pp.ProductId) &&
                         (pp.RecordedAt >= from ||
                          !dbContext.PricePoints.Any(q => q.ProductId == pp.ProductId &&
                              q.ProductUrlId == pp.ProductUrlId &&
                              q.RecordedAt > pp.RecordedAt && q.RecordedAt < from)))
            .Select(pp => new { pp.ProductId, pp.ProductUrlId, pp.RecordedAt, pp.Price, pp.Currency })
            .ToListAsync(cancellationToken);
        var pointsByProduct = points.ToLookup(pp => pp.ProductId);

        return products.ToDictionary(p => p.Id, product => pointsByProduct[product.Id]
            .GroupBy(pp => pp.ProductUrlId)
            .Select(g => new PriceSeries.UrlSeries(
                g.OrderBy(pp => pp.RecordedAt)
                    .Select(pp => new PriceSeries.Point(pp.RecordedAt, pp.Price, pp.Currency))
                    .ToList(),
                // A URL that is gone (null id) or no longer scraped does not hold its last price up to now.
                product.ProductUrls.FirstOrDefault(u => u.Id == g.Key) is { } url &&
                url.Status != ProductUrlStatus.Paused && !url.IsOutOfStock))
            .ToList());
    }
}
