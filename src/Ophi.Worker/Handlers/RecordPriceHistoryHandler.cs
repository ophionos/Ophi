using Microsoft.EntityFrameworkCore;
using Ophi.Domain.Entities;
using Ophi.Domain.Messages.Events;
using Ophi.Infrastructure.Persistence;
using Wolverine.Attributes;

namespace Ophi.Worker.Handlers;

[WolverineHandler]
[LocalQueue("events")]
public static class RecordPriceHistoryHandler
{
    public static async Task HandleAsync(
        RecordPriceHistoryRequested request,
        OphiDbContext dbContext,
        TimeProvider timeProvider,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var @event = request.Update;
        logger.LogDebug("Recording price history for product {ProductId}", @event.ProductId);

        // History is per-URL — log the URL-level price (what was just scraped at this URL), not the
        // product MIN, which may belong to a different URL. For single-URL events both coincide,
        // so fall back to NewPrice/Currency when the URL-level fields are absent.
        var urlPrice = @event.UrlPrice ?? @event.NewPrice;
        var urlCurrency = @event.UrlCurrency ?? @event.Currency;

        // Skip recording if the price hasn't changed from the last recorded point for this URL. The same number in
        // another currency (a corrected store setting) is a change: every history read filters by currency.
        var last = await dbContext.PricePoints
            .Where(pp => pp.ProductUrlId == @event.ProductUrlId)
            .OrderByDescending(pp => pp.RecordedAt)
            .Select(pp => new { pp.Price, pp.Currency })
            .FirstOrDefaultAsync(cancellationToken);

        if (last != null && last.Price == urlPrice && string.Equals(last.Currency, urlCurrency, StringComparison.OrdinalIgnoreCase))
        {
            logger.LogDebug("Price unchanged for product {ProductId} ({Price}), skipping price point",
                @event.ProductId, urlPrice);
            return;
        }

        var pricePoint = new PricePoint
        {
            Id = Guid.CreateVersion7(),
            ProductId = @event.ProductId,
            ProductUrlId = @event.ProductUrlId,
            Price = urlPrice,
            Currency = urlCurrency,
            RecordedAt = timeProvider.GetUtcNow().UtcDateTime
        };

        dbContext.PricePoints.Add(pricePoint);
        await dbContext.SaveChangesAsync(cancellationToken);

        logger.LogInformation("Recorded price point for product {ProductId}: {Price} {Currency}",
            @event.ProductId, urlPrice, urlCurrency);
    }
}
