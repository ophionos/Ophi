using Microsoft.EntityFrameworkCore;
using Ophi.Domain.Entities;
using Ophi.Domain.Enums;
using Ophi.Domain.Messages.Events;
using Ophi.Infrastructure.Persistence;
using Wolverine.Attributes;

namespace Ophi.Worker.Handlers;

/// <summary>
/// Tells the user in the app that a channel could not deliver an alert. One notice per channel until it is
/// read: a mail server that is down for a day fails every alert of that day.
/// </summary>
[WolverineHandler]
public static class AlertDeliveryFailedHandler
{
    public static async Task<LiveUpdate?> HandleAsync(
        AlertDeliveryFailed failure, OphiDbContext dbContext, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        var channel = failure.Channel;
        Guid userId;
        Guid? productId = null, basketId = null;

        if (failure.WebhookTargetId is { } targetId)
        {
            var target = await dbContext.WebhookTargets.AsNoTracking().FirstOrDefaultAsync(t => t.Id == targetId, cancellationToken);
            if (target is null) return null;
            (userId, channel) = (target.UserId, $"{channel} {target.Name}");
        }
        else if (await dbContext.Alerts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == failure.AlertId, cancellationToken) is { } alert)
        {
            (userId, productId) = (alert.UserId, alert.ProductId);
        }
        else if (await dbContext.BasketAlerts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == failure.AlertId, cancellationToken) is { } basketAlert)
        {
            (userId, basketId) = (basketAlert.UserId, basketAlert.BasketId);
        }
        else
        {
            return null; // Deleted while the delivery was being retried.
        }

        var title = Notification.BuildTitle("Alert not delivered", channel);
        if (await dbContext.Notifications.AnyAsync(
                n => n.UserId == userId && !n.IsRead && n.Type == NotificationType.System && n.Title == title, cancellationToken))
            return null;

        var now = timeProvider.GetUtcNow().UtcDateTime;
        dbContext.Notifications.Add(new Notification
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            ProductId = productId,
            BasketId = basketId,
            Type = NotificationType.System,
            Title = title,
            Message = "Ophi could not send an alert through this channel and stopped trying. Check it under Settings, Notifications. "
                + "More failures are not reported until you mark this as read.",
            CreatedAt = now,
            UpdatedAt = now
        });
        await dbContext.SaveChangesAsync(cancellationToken);
        return new LiveUpdate(userId, LiveUpdate.Notification, productId);
    }
}
