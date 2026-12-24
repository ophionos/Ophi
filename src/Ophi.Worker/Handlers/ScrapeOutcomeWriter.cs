using Microsoft.EntityFrameworkCore;
using Ophi.Domain.Entities;
using Ophi.Domain.Services;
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

    /// <summary>
    /// When the scraped currency shows that this URL's USD label was wrong all along
    /// (<see cref="MislabelledCurrency"/>), corrects the label on its price, its history and the product's
    /// alerts: their targets were set against that same number. Call it before the price is recorded.
    /// </summary>
    public static async Task CorrectCurrencyLabelAsync(
        OphiDbContext dbContext, ProductUrl productUrl, Product product, decimal price, string? currency,
        CancellationToken cancellationToken)
    {
        if (!MislabelledCurrency.IsCorrection(productUrl.Currency, productUrl.CurrentPrice, currency, price))
            return;

        productUrl.Currency = currency!;
        await dbContext.PricePoints
            .Where(p => p.ProductUrlId == productUrl.Id && p.Currency == "USD")
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Currency, currency!), cancellationToken);

        // Another store of the product may really be priced in USD, and the targets may mean that one.
        if (await dbContext.ProductUrls.AnyAsync(
                u => u.ProductId == product.Id && u.Id != productUrl.Id && u.CurrentPrice != null && u.Currency == "USD",
                cancellationToken))
            return;

        if (product.Currency == "USD")
            product.Currency = currency!;
        await dbContext.Alerts
            .Where(a => a.ProductId == product.Id && a.Currency == "USD")
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.Currency, currency!), cancellationToken);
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
