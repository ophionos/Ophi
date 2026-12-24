using Ophi.Domain.Messages.Events;
using Ophi.Infrastructure.Webhooks;
using Wolverine.Attributes;

namespace Ophi.Worker.Handlers;

/// <summary>
/// Channel handler for the outbound-webhook leg of a basket alert fire (<c>basket_alert_fired</c>).
/// Each target that is down gets its own <see cref="WebhookRetryRequested"/>.
/// </summary>
[WolverineHandler]
[LocalQueue("notifications")]
public static class SendBasketAlertWebhookHandler
{
    public static async Task<WebhookRetryRequested[]> HandleAsync(
        SendBasketAlertWebhookRequested @event,
        IWebhookDispatchService webhookDispatchService,
        TimeProvider timeProvider,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var payload = new BasketAlertWebhookPayload(
            @event.BasketId, @event.BasketName, @event.Store, @event.Total, @event.TargetTotal,
            @event.Currency, @event.Url, timeProvider.GetUtcNow().UtcDateTime);

        var retries = await webhookDispatchService.DispatchBasketAlertAsync(@event.UserId, payload, cancellationToken);

        logger.LogInformation("Basket alert webhooks dispatched for basket {BasketId} (alert {AlertId})",
            @event.BasketId, @event.BasketAlertId);
        return retries;
    }
}
