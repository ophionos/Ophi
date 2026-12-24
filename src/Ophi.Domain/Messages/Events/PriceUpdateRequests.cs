namespace Ophi.Domain.Messages.Events;

// One message per consumer of a PriceUpdatedEvent, so each succeeds or retries alone. As handlers of one
// message they shared a chain: when a later one failed, the retry ran the alert check again, found the
// alert it had already claimed in cooldown, and the alert was never sent.

/// <summary>Check the product's alerts against the new price.</summary>
public record CheckAlertsRequested(PriceUpdatedEvent Update);

/// <summary>Check the alerts of the baskets that hold the product.</summary>
public record CheckBasketAlertsRequested(PriceUpdatedEvent Update);

/// <summary>Write the scraped URL's price point.</summary>
public record RecordPriceHistoryRequested(PriceUpdatedEvent Update);

/// <summary>Send the user's <c>price_changed</c> webhooks.</summary>
public record DispatchPriceChangedWebhookRequested(PriceUpdatedEvent Update);
