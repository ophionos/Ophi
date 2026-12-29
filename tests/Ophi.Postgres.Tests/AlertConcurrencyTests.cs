using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ophi.Domain.Entities;
using Ophi.Domain.Enums;
using Ophi.Domain.Messages.Events;
using Ophi.Infrastructure.Settings;
using Ophi.TestHelpers;
using Ophi.Worker.Handlers;

namespace Ophi.Postgres.Tests;

/// <summary>
/// Issue #18 on real Postgres: the Alert xmin optimistic-concurrency token must turn a cross-worker
/// alert-firing race into a <see cref="DbUpdateConcurrencyException"/> the worker can absorb, so two
/// worker processes can't double-fire. xmin only exists on Postgres, so the SQLite unit tier cannot
/// cover this — and a naive "two concurrent events → one notification" test would pass via the cooldown
/// check without the token ever engaging. These two tests are deterministic and exercise the token
/// directly.
/// </summary>
[Collection("Postgres")]
public class AlertConcurrencyTests(PostgresFixture fixture)
{
    private static readonly IOptions<AlertSettings> AlertSettings =
        Options.Create(new AlertSettings { CooldownMinutes = 60, MaxAlertsPerUser = 100 });

    [Fact]
    public async Task Alert_HasXminConcurrencyToken_SecondWriteThrows()
    {
        // Proves xmin is actually wired as a concurrency token: if it weren't, both saves would
        // succeed and no exception would be thrown.
        var alertId = await SeedTriggerableAlertAsync();

        await using var ctx1 = fixture.CreateContext();
        await using var ctx2 = fixture.CreateContext();

        var a1 = await ctx1.Alerts.SingleAsync(a => a.Id == alertId, TestContext.Current.CancellationToken);
        var a2 = await ctx2.Alerts.SingleAsync(a => a.Id == alertId, TestContext.Current.CancellationToken);

        a1.Trigger(DateTime.UtcNow);
        await ctx1.SaveChangesAsync(TestContext.Current.CancellationToken); // wins; bumps xmin

        a2.Trigger(DateTime.UtcNow);
        var act = async () => await ctx2.SaveChangesAsync(TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<DbUpdateConcurrencyException>(
            "the second writer holds a stale xmin and must lose the race");
    }

    [Fact]
    public async Task CheckAlertsHandler_OnConcurrencyConflict_EmitsNothing_AndDoesNotFire()
    {
        // Deterministically forces the conflict without racing: the handler's context pre-tracks the
        // alert (stale xmin), then a second context bumps the row. When the handler stamps
        // LastTriggeredAt and saves, its WHERE xmin = <stale> matches 0 rows → DbUpdateConcurrencyException
        // → the handler's catch → returns []. This exercises the real lost-write path end to end.
        var alertId = await SeedTriggerableAlertAsync();
        var productId = await ProductIdForAsync(alertId);

        await using var handlerCtx = fixture.CreateContext();

        // Pre-load (and thus track, with the current xmin) the same way the handler queries.
        _ = await handlerCtx.Alerts
            .Where(a => a.IsActive && a.ProductId == productId)
            .Include(a => a.Product)
            .Include(a => a.User)
            .ToListAsync(TestContext.Current.CancellationToken);

        // A concurrent worker bumps the alert row, advancing its xmin past what handlerCtx tracks.
        // Only TriggerCount moves: LastTriggeredAt must stay null for the rollback assertion below.
        await using (var otherCtx = fixture.CreateContext())
        {
            await otherCtx.Alerts
                .Where(a => a.Id == alertId)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.TriggerCount, a => a.TriggerCount + 1),
                    TestContext.Current.CancellationToken);
        }

        // Act — handler runs against its stale-tracked context.
        var result = await CheckAlertsHandler.HandleAsync(
            new CheckAlertsRequested(new PriceUpdatedEvent(productId, null, 45m, "USD", Guid.NewGuid())),
            handlerCtx, AlertSettings, TimeProvider.System, NullLogger.Instance,
            TestContext.Current.CancellationToken);

        // Assert — no events emitted, and the lost write means LastTriggeredAt never committed.
        result.Should().BeEmpty("the conflicting batch must be dropped, not re-fired");

        await using var verifyCtx = fixture.CreateContext();
        var alert = await verifyCtx.Alerts.SingleAsync(a => a.Id == alertId, TestContext.Current.CancellationToken);
        alert.LastTriggeredAt.Should().BeNull("the losing handler's stamp must have rolled back");
    }

    [Fact]
    public async Task DeleteAlert_WhileTheCheckerClaimsIt_StillDeletes()
    {
        var alertId = await SeedTriggerableAlertAsync();
        await using var ctx = fixture.CreateContext();
        var tracked = await ctx.Alerts.SingleAsync(a => a.Id == alertId, TestContext.Current.CancellationToken);
        await using (var other = fixture.CreateContext())
        {
            await other.Alerts.Where(a => a.Id == alertId)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.TriggerCount, 1), TestContext.Current.CancellationToken);
        }

        await new Ophi.Api.Features.Alerts.DeleteAlert.Handler(ctx, NullLogger<Ophi.Api.Features.Alerts.DeleteAlert.Handler>.Instance)
            .Handle(new Ophi.Api.Features.Alerts.DeleteAlert.Command(alertId, tracked.UserId), TestContext.Current.CancellationToken);

        await using var verify = fixture.CreateContext();
        (await verify.Alerts.AnyAsync(a => a.Id == alertId, TestContext.Current.CancellationToken)).Should().BeFalse();
    }

    private async Task<Guid> SeedTriggerableAlertAsync()
    {
        var userId = Guid.NewGuid();
        var alertId = Guid.NewGuid();

        await using var ctx = fixture.CreateContext();
        ctx.Users.Add(TestEntityFactory.User(userId).Build());

        // CurrentPrice 45 is below the alert target 50, so a Below alert should trigger.
        var product = TestEntityFactory.Product(userId).Named("Widget").Priced(45m).Build();
        ctx.Products.Add(product);
        ctx.ProductUrls.Add(TestEntityFactory.ProductUrl(product.Id).Priced(45m).Build());
        ctx.Alerts.Add(new Alert
        {
            Id = alertId,
            ProductId = product.Id,
            UserId = userId,
            TargetPrice = 50m,
            ReferencePrice = 100m,
            Condition = AlertCondition.Below,
            IsActive = true
        });

        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);
        return alertId;
    }

    private async Task<Guid> ProductIdForAsync(Guid alertId)
    {
        await using var ctx = fixture.CreateContext();
        return await ctx.Alerts.Where(a => a.Id == alertId).Select(a => a.ProductId)
            .SingleAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task SendAlertNotificationHandler_UserPausesDuringTheDelivery_StillDelivers()
    {
        // The firing is already claimed, so dropping it here would lose the alert for a whole cooldown.
        var alertId = await SeedTriggerableAlertAsync();
        var productId = await ProductIdForAsync(alertId);
        await using var handlerCtx = fixture.CreateContext();
        _ = await handlerCtx.Alerts.SingleAsync(a => a.Id == alertId, TestContext.Current.CancellationToken);
        await using (var other = fixture.CreateContext())
        {
            (await other.Alerts.SingleAsync(a => a.Id == alertId, TestContext.Current.CancellationToken)).Pause();
            await other.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var outgoing = await SendAlertNotificationHandler.HandleAsync(
            new AlertTriggeredEvent(alertId, productId, handlerCtx.Alerts.Local.Single().UserId, 45m, 50m, "USD"),
            handlerCtx, TimeProvider.System, NullLogger.Instance, TestContext.Current.CancellationToken);

        outgoing.Should().NotBeEmpty();
        await using var verify = fixture.CreateContext();
        (await verify.Notifications.CountAsync(n => n.ProductId == productId, TestContext.Current.CancellationToken)).Should().Be(1);
        var alert = await verify.Alerts.SingleAsync(a => a.Id == alertId, TestContext.Current.CancellationToken);
        alert.TriggerCount.Should().Be(1);
        alert.IsActive.Should().BeFalse("the pause is kept");
    }
}
