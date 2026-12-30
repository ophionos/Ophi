using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Ophi.Domain.Entities;
using Ophi.Domain.Services;
using Ophi.Infrastructure.Formatting;
using Ophi.Infrastructure.Persistence;
using Ophi.Infrastructure.Persistence.Configurations;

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
    /// Locks the product row until <see cref="SaveAsync"/>, so that two URLs of one product, scraped in
    /// parallel, apply their results one after the other. Each aggregates over the prices it reads for the
    /// others; without the lock both read before the other saved, and the later save kept the wrong MIN and
    /// missed the drop. Call it after the scrape (which takes up to minutes) and before
    /// <see cref="ReloadAsync"/>. SQLite has no row locks, and one writer at a time anyway.
    /// </summary>
    public static async Task<IDbContextTransaction?> LockProductAsync(
        OphiDbContext dbContext, Guid productId, CancellationToken cancellationToken)
    {
        if (!dbContext.Database.IsNpgsql()) return null;

        var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        await dbContext.Database.ExecuteSqlAsync(
            $"""SELECT 1 FROM "Products" WHERE "Id" = {productId} FOR UPDATE""", cancellationToken);
        return transaction;
    }

    /// <summary>Saves the outcome and releases the lock of <see cref="LockProductAsync"/>.</summary>
    public static async Task SaveAsync(
        OphiDbContext dbContext, IDbContextTransaction? transaction, CancellationToken cancellationToken)
    {
        await dbContext.SaveChangesAsync(cancellationToken);
        if (transaction != null)
            await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// When the scraped currency shows that this URL's USD label was wrong all along
    /// (<see cref="MislabelledCurrency"/>), corrects the label on its price, its history and the product's
    /// alerts: their targets were set against that same number. Call it before the price is recorded, and when it
    /// returns true (the label was corrected) call <see cref="CorrectBasketAlertsAsync"/> after the save.
    /// </summary>
    public static async Task<bool> CorrectCurrencyLabelAsync(
        OphiDbContext dbContext, ProductUrl productUrl, Product product, decimal price, string? currency,
        CancellationToken cancellationToken)
    {
        if (!MislabelledCurrency.IsCorrection(productUrl.Currency, productUrl.CurrentPrice, currency, price))
            return false;

        productUrl.Currency = currency!;
        await dbContext.PricePoints
            .Where(p => p.ProductUrlId == productUrl.Id && p.Currency == "USD")
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Currency, currency!), cancellationToken);

        // Another store of the product may really be priced in USD, and the targets may mean that one.
        if (await dbContext.ProductUrls.AnyAsync(
                u => u.ProductId == product.Id && u.Id != productUrl.Id && u.CurrentPrice != null && u.Currency == "USD",
                cancellationToken))
            return true;

        if (product.Currency == "USD")
            product.Currency = currency!;
        await dbContext.Alerts
            .Where(a => a.ProductId == product.Id && a.Currency == "USD")
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.Currency, currency!), cancellationToken);
        return true;
    }

    /// <summary>
    /// Moves the USD basket alerts that watch a corrected URL (see <see cref="CorrectCurrencyLabelAsync"/>)
    /// to its currency, once every priced URL they cover has it: the store's, or all of them for the best
    /// store. Until then the target may mean dollars.
    /// Call it after the corrected URL is saved: when two products of a basket are corrected at the same
    /// time, the later one must see both.
    /// </summary>
    public static async Task CorrectBasketAlertsAsync(
        OphiDbContext dbContext, ProductUrl productUrl, CancellationToken cancellationToken)
    {
        var currency = productUrl.Currency;
        var correctedHost = SiteHost.Of(productUrl.Url);
        var alerts = await dbContext.BasketAlerts
            .Where(a => a.Currency == "USD" &&
                        dbContext.BasketItems.Any(i => i.BasketId == a.BasketId && i.ProductId == productUrl.ProductId))
            .Select(a => new { a.Id, a.BasketId, a.Host })
            .ToListAsync(cancellationToken);

        var corrected = new List<Guid>();
        foreach (var basket in alerts.GroupBy(a => a.BasketId))
        {
            var urls = (await dbContext.ProductUrls
                    .Where(u => u.CurrentPrice != null &&
                                dbContext.BasketItems.Any(i => i.BasketId == basket.Key && i.ProductId == u.ProductId))
                    .Select(u => new { u.Url, u.Currency })
                    .ToListAsync(cancellationToken))
                .Select(u => (Host: SiteHost.Of(u.Url), u.Currency))
                .ToList();

            corrected.AddRange(basket
                .Where(a =>
                {
                    var host = a.Host is null ? null : SiteHost.Normalize(a.Host);
                    return (host is null || host == correctedHost)
                        && urls.Where(u => host is null || u.Host == host)
                            .All(u => string.Equals(u.Currency, currency, StringComparison.OrdinalIgnoreCase));
                })
                .Select(a => a.Id));
        }
        if (corrected.Count == 0) return;

        await dbContext.BasketAlerts
            .Where(a => corrected.Contains(a.Id) && a.Currency == "USD")
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.Currency, currency), cancellationToken);
    }

    public static ScrapeLog BuildSuccessLog(
        Guid productId,
        Guid productUrlId,
        decimal? price,
        long durationMs,
        string storeDomain,
        bool isOutOfStock = false) => new()
    {
        Id = Guid.CreateVersion7(),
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
        Id = Guid.CreateVersion7(),
        ProductId = productId,
        ProductUrlId = productUrlId,
        Success = false,
        // The text can quote the page or a server's reply; a row that does not fit would lose the outcome.
        Error = error is null ? null : TextTruncator.Truncate(error, ScrapeLogConfiguration.ErrorMaxLength),
        DurationMs = (int)durationMs,
        StoreDomain = storeDomain
    };
}
