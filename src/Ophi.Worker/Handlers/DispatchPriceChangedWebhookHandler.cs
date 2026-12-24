using Microsoft.EntityFrameworkCore;
using Ophi.Domain.Extensions;
using Ophi.Domain.Messages.Events;
using Ophi.Infrastructure.Persistence;
using Ophi.Infrastructure.Webhooks;
using Wolverine.Attributes;

namespace Ophi.Worker.Handlers;

[WolverineHandler]
// Not the serial "events" queue: a target that hangs would hold back every alert check.
[LocalQueue("webhooks")]
public static class DispatchPriceChangedWebhookHandler
{
    public static async Task HandleAsync(
        DispatchPriceChangedWebhookRequested request,
        OphiDbContext dbContext,
        IWebhookDispatchService webhookDispatchService,
        TimeProvider timeProvider,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var @event = request.Update;
        // Only dispatch when price actually changed (not same-value re-check)
        if (@event.OldPrice.HasValue && @event.OldPrice.Value == @event.NewPrice)
            return;

        var product = await dbContext.Products
            .AsNoTracking()
            .Include(p => p.ProductUrls)
            .FirstOrDefaultAsync(p => p.Id == @event.ProductId, cancellationToken);

        if (product == null) return;

        var productUrl = (product.GetBestPricedUrl() ?? product.GetPrimaryUrl())?.Url ?? "";

        var payload = new WebhookPayload(
            ProductId: product.Id,
            ProductName: product.Name,
            ProductUrl: productUrl,
            OldPrice: @event.OldPrice,
            NewPrice: @event.NewPrice,
            Currency: @event.Currency,
            Timestamp: timeProvider.GetUtcNow().UtcDateTime
        );

        try
        {
            await webhookDispatchService.DispatchAsync(WebhookEvents.PriceChanged, product.UserId, payload, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to dispatch price_changed webhook for product {ProductId}", product.Id);
        }
    }
}
