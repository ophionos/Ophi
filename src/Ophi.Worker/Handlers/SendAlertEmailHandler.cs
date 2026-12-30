using Ophi.Domain.Messages.Events;
using Ophi.Infrastructure.Email;
using Wolverine.Attributes;

namespace Ophi.Worker.Handlers;

/// <summary>
/// Channel handler for the email leg of an alert fire. Runs on the notifications queue
/// so it can be retried independently of Discord and outbound-webhook delivery — a
/// transient SMTP outage no longer takes down the rest of the alert pipeline.
/// </summary>
[WolverineHandler]
public static class SendAlertEmailHandler
{
    public static async Task HandleAsync(
        SendAlertEmailRequested @event,
        IEmailService emailService,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        // Email alerts are on by default, also on a server without SMTP, where every retry fails the same way.
        if (!emailService.IsConfigured)
        {
            logger.LogDebug("SMTP is not configured; no email for alert {AlertId}", @event.AlertId);
            return;
        }

        await emailService.SendPriceAlertAsync(new PriceAlertEmail(
            @event.RecipientEmail,
            @event.RecipientName,
            @event.ProductName,
            @event.ProductUrl,
            @event.CurrentPrice,
            @event.TargetPrice,
            @event.Currency,
            @event.Condition,
            @event.Store
        ), cancellationToken);

        logger.LogInformation("Alert email sent to {Email} for product {ProductName} (alert {AlertId})",
            @event.RecipientEmail, @event.ProductName, @event.AlertId);
    }
}
