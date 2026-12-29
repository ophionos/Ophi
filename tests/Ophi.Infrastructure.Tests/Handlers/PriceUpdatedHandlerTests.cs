using FluentAssertions;
using Ophi.Domain.Messages.Events;
using Ophi.Worker.Handlers;

namespace Ophi.Infrastructure.Tests.Handlers;

public class PriceUpdatedHandlerTests
{
    [Fact]
    public void Handle_PriceUnchanged_SendsNoWebhookButKeepsHistoryAndAlerts()
    {
        var messages = PriceUpdatedHandler.Handle(new PriceUpdatedEvent(Guid.NewGuid(), 80m, 80m, "USD"));

        messages.Select(m => m.GetType()).Should().BeEquivalentTo(
            [typeof(RecordPriceHistoryRequested), typeof(CheckAlertsRequested), typeof(CheckBasketAlertsRequested)]);
    }

    [Fact]
    public void Handle_ProductMinUnchanged_SendsNoWebhook_EvenIfNonMinUrlMoved()
    {
        var messages = PriceUpdatedHandler.Handle(new PriceUpdatedEvent(
            Guid.NewGuid(), 50m, 50m, "USD", Guid.NewGuid(), UrlPrice: 90m, UrlCurrency: "USD"));

        messages.OfType<DispatchPriceChangedWebhookRequested>().Should().BeEmpty();
    }

    [Theory]
    [InlineData(100)]
    [InlineData(null)]
    public void Handle_PriceChangedOrFirstSeen_SendsWebhook(int? oldPrice)
    {
        var @event = new PriceUpdatedEvent(Guid.NewGuid(), oldPrice, 80m, "USD");

        var messages = PriceUpdatedHandler.Handle(@event);

        messages.OfType<DispatchPriceChangedWebhookRequested>().Should().ContainSingle()
            .Which.Update.Should().Be(@event);
    }
}
