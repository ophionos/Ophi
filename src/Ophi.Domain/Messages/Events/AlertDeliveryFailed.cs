namespace Ophi.Domain.Messages.Events;

/// <summary>
/// A channel gave up on an alert, so the user must hear of it in the app. Names the alert (a product or a
/// basket alert) or, for a webhook, the target; the handler finds the user through it.
/// </summary>
public record AlertDeliveryFailed(string Channel, Guid? AlertId = null, Guid? WebhookTargetId = null);
