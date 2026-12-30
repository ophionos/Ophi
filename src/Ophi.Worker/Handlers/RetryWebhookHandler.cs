using Ophi.Domain.Messages.Events;
using Ophi.Infrastructure.Webhooks;
using Wolverine.Attributes;

namespace Ophi.Worker.Handlers;

/// <summary>Retries an alert webhook on the delivery schedule (<c>WolverineConfig.DeliveryRetryDelays</c>);
/// a target that rejects it is reported to the user at once.</summary>
[WolverineHandler]
public static class RetryWebhookHandler
{
    public static async Task<AlertDeliveryFailed?> HandleAsync(
        WebhookRetryRequested retry, IWebhookDispatchService webhookDispatchService, CancellationToken cancellationToken) =>
        await webhookDispatchService.RetryAsync(retry, cancellationToken)
            ? null
            : new AlertDeliveryFailed("Webhook", WebhookTargetId: retry.TargetId);
}
