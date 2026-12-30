using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Ophi.Domain.Entities;
using Ophi.Domain.Enums;
using Ophi.Domain.Messages.Events;
using Ophi.Infrastructure.Tests.Helpers;
using Ophi.TestHelpers;
using Ophi.Worker.Configuration;
using Ophi.Worker.Handlers;

namespace Ophi.Infrastructure.Tests.Handlers;

public class AlertDeliveryFailedHandlerTests : HandlerTestBase
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<LiveUpdate?> Handle(AlertDeliveryFailed failure) =>
        AlertDeliveryFailedHandler.HandleAsync(failure, DbContext, TimeProvider.System, Ct);

    private async Task<Alert> ArrangeAlert()
    {
        var (product, url) = TestEntityFactory.CreateProduct("Lamp", TestUserId);
        var alert = TestEntityFactory.CreateAlert(product.Id, TestUserId, 50m);
        DbContext.AddRange(product, url, alert);
        await DbContext.SaveChangesAsync(Ct);
        return alert;
    }

    [Fact]
    public async Task HandleAsync_TellsTheUserOncePerChannel_UntilTheNoticeIsRead()
    {
        var alert = await ArrangeAlert();

        (await Handle(new("Email", alert.Id)))!.UserId.Should().Be(TestUserId);
        (await Handle(new("Email", alert.Id))).Should().BeNull();
        (await Handle(new("Discord", alert.Id))).Should().NotBeNull();

        var notices = await DbContext.Notifications.ToListAsync(Ct);
        notices.Select(n => n.Title).Should().BeEquivalentTo("Alert not delivered: Email", "Alert not delivered: Discord");
        notices.Should().OnlyContain(n => n.Type == NotificationType.System && n.ProductId == alert.ProductId);

        notices.ForEach(n => n.IsRead = true);
        await DbContext.SaveChangesAsync(Ct);
        (await Handle(new("Email", alert.Id))).Should().NotBeNull();
    }

    [Fact]
    public async Task HandleAsync_BasketAlertAndWebhook_FindTheirUser()
    {
        var basket = new Basket { Id = Guid.NewGuid(), UserId = TestUserId, Name = "Desk" };
        var basketAlert = new BasketAlert { Id = Guid.NewGuid(), BasketId = basket.Id, UserId = TestUserId, TargetTotal = 60m, Currency = "EUR" };
        var target = new WebhookTarget { Id = Guid.NewGuid(), UserId = TestUserId, Name = "Home", Url = "https://hooks.example/x" };
        DbContext.AddRange(basket, basketAlert, target);
        await DbContext.SaveChangesAsync(Ct);

        await Handle(new("Telegram", basketAlert.Id));
        await Handle(new("Webhook", WebhookTargetId: target.Id));

        var notices = await DbContext.Notifications.ToListAsync(Ct);
        notices.Should().ContainSingle(n => n.Title == "Alert not delivered: Telegram" && n.BasketId == basket.Id);
        notices.Should().ContainSingle(n => n.Title == "Alert not delivered: Webhook Home");
    }

    [Fact]
    public async Task HandleAsync_AlertDeletedMeanwhile_DoesNothing()
    {
        (await Handle(new("Email", Guid.NewGuid()))).Should().BeNull();
        (await DbContext.Notifications.AnyAsync(Ct)).Should().BeFalse();
    }

    [Fact]
    public void FailureOf_CoversEveryDeliveryMessage()
    {
        foreach (var type in WolverineConfig.DeliveryMessages)
            WolverineConfig.FailureOf(System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(type))
                .Should().NotBeNull($"{type.Name} is retried and then given up on");
    }
}
