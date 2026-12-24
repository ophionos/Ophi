using Ophi.Domain.Messages.Events;
using Ophi.Infrastructure.Webhooks;
using Wolverine.Attributes;

namespace Ophi.Worker.Handlers;

/// <summary>Retries an alert webhook on the delivery schedule (<c>WolverineConfig.DeliveryRetryDelays</c>).</summary>
[WolverineHandler]
[LocalQueue("webhooks")]
public static class RetryWebhookHandler
{
    public static Task HandleAsync(
        WebhookRetryRequested retry, IWebhookDispatchService webhookDispatchService, CancellationToken cancellationToken) =>
        webhookDispatchService.RetryAsync(retry, cancellationToken);
}
