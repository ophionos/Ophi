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
    public static OutgoingMessages Handle(PriceUpdatedEvent @event)
    {
        OutgoingMessages messages =
        [
            new RecordPriceHistoryRequested(@event),
            new CheckAlertsRequested(@event),
            new CheckBasketAlertsRequested(@event)
        ];
        // The webhook reports a change. History and alerts need every check (Alert.TrackReference).
        if (!(@event.OldPrice.HasValue && @event.OldPrice.Value == @event.NewPrice))
            messages.Add(new DispatchPriceChangedWebhookRequested(@event));
        return messages;
    }
}
