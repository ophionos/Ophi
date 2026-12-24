using Ophi.Domain.Messages.Events;
using Wolverine;
using Wolverine.Attributes;

namespace Ophi.Worker.Handlers;

/// <summary>
/// Hands a price update to its consumers, one message each. Do not add a second handler for
/// <see cref="PriceUpdatedEvent"/>: it would share this chain and its retries.
/// </summary>
[WolverineHandler]
[LocalQueue("events")]
public static class PriceUpdatedHandler
{
    public static OutgoingMessages Handle(PriceUpdatedEvent @event) =>
    [
        new RecordPriceHistoryRequested(@event),
        new CheckAlertsRequested(@event),
        new CheckBasketAlertsRequested(@event),
        new DispatchPriceChangedWebhookRequested(@event)
    ];
}
