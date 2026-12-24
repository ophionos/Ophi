using Microsoft.EntityFrameworkCore;
using Ophi.Domain.Entities;
using Ophi.Infrastructure.Persistence;

namespace Ophi.Worker.Handlers;

/// <summary>
/// Builds <see cref="ScrapeLog"/> entries for the scrape handlers. Centralizes the otherwise
/// duplicated <c>new ScrapeLog { ... }</c> constructions in <see cref="ScrapeNewProductHandler"/>
/// and <see cref="CheckProductPriceHandler"/>.
/// </summary>
internal static class ScrapeOutcomeWriter
{
    /// <summary>
    /// Refreshes both rows after a scrape. Another URL of the product, or the user, may have changed them
    /// meanwhile; a stale <see cref="Product.CurrentPrice"/> reported the same drop twice. False when a row is gone.
    /// </summary>
    public static async Task<bool> ReloadAsync(
        OphiDbContext dbContext, ProductUrl productUrl, Product product, CancellationToken cancellationToken)
    {
        await dbContext.Entry(productUrl).ReloadAsync(cancellationToken);
        await dbContext.Entry(product).ReloadAsync(cancellationToken);
        return dbContext.Entry(productUrl).State != EntityState.Detached
            && dbContext.Entry(product).State != EntityState.Detached;
    }

    public static ScrapeLog BuildSuccessLog(
        Guid productId,
        Guid productUrlId,
        decimal? price,
        long durationMs,
        string storeDomain,
        bool isOutOfStock = false) => new()
    {
        Id = Guid.NewGuid(),
        ProductId = productId,
        ProductUrlId = productUrlId,
        Success = true,
        Price = price,
        IsOutOfStock = isOutOfStock,
        DurationMs = (int)durationMs,
        StoreDomain = storeDomain
    };

    public static ScrapeLog BuildFailureLog(
        Guid productId,
        Guid productUrlId,
        string? error,
        long durationMs,
        string storeDomain) => new()
    {
        Id = Guid.NewGuid(),
        ProductId = productId,
        ProductUrlId = productUrlId,
        Success = false,
        Error = error,
        DurationMs = (int)durationMs,
        StoreDomain = storeDomain
    };
}
