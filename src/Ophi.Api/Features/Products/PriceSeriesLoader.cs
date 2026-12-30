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
        // The point each URL held when the window opened: one index lookup for each URL. Asking every old point
        // whether a later one exists gives the same rows, but its cost grows with the square of the history.
        // Filter by URL alone: adding ProductId makes Postgres combine two indexes and sort, at 25x the reads.
        var heldIds = await dbContext.ProductUrls
            .Where(u => productIds.Contains(u.ProductId))
            .Select(u => dbContext.PricePoints
                .Where(pp => pp.ProductUrlId == u.Id && pp.RecordedAt < from)
                .OrderByDescending(pp => pp.RecordedAt).Select(pp => (Guid?)pp.Id).FirstOrDefault())
            .ToListAsync(cancellationToken);
        // The points of deleted URLs have no URL and count as one for each product.
        heldIds.AddRange(await dbContext.Products
            .Where(p => productIds.Contains(p.Id))
            .Select(p => dbContext.PricePoints
                .Where(pp => pp.ProductUrlId == null && pp.ProductId == p.Id && pp.RecordedAt < from)
                .OrderByDescending(pp => pp.RecordedAt).Select(pp => (Guid?)pp.Id).FirstOrDefault())
            .ToListAsync(cancellationToken));
        var held = heldIds.OfType<Guid>().ToList();

        var points = await dbContext.PricePoints
            .AsNoTracking()
            .Where(pp => (productIds.Contains(pp.ProductId) && pp.RecordedAt >= from) || held.Contains(pp.Id))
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
