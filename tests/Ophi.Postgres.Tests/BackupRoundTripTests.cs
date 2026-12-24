using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ophi.Api.Features.Account;
using Ophi.Domain.Entities;
using Ophi.Infrastructure.Settings;
using Ophi.TestHelpers;

namespace Ophi.Postgres.Tests;

/// <summary>
/// Export from one account, import into another, on real Postgres: exercises the import transaction,
/// the unique indexes it must respect (tag / group / store names per user) and timestamptz round-trips.
/// </summary>
[Collection("Postgres")]
public class BackupRoundTripTests(PostgresFixture fixture)
{
    [Fact]
    public async Task ExportThenImport_IntoAnotherAccount_ReproducesTheData_AndIsIdempotent()
    {
        var source = Guid.NewGuid();
        var target = Guid.NewGuid();
        var succeededAt = new DateTime(2026, 9, 19, 8, 0, 0, DateTimeKind.Utc);
        var triggeredAt = new DateTime(2026, 9, 18, 7, 0, 0, DateTimeKind.Utc);
        await using (var ctx = fixture.CreateContext())
        {
            ctx.Users.Add(TestEntityFactory.User(source).Build());
            ctx.Users.Add(TestEntityFactory.User(target).Build());
            var tag = new Tag { Id = Guid.NewGuid(), UserId = source, Name = "Audio" };
            ctx.Tags.Add(tag);
            var product = TestEntityFactory.Product(source).Named("Sony XM5").Priced(299m).Build();
            var url = new ProductUrl
            {
                Id = Guid.NewGuid(), ProductId = product.Id, Url = $"https://shop.test/{Guid.NewGuid()}",
                CurrentPrice = 299m, LastSucceededAt = succeededAt
            };
            ctx.StoreConfigurations.Add(new StoreConfiguration { Id = Guid.NewGuid(), UserId = source, StoreId = "auto", Name = "Auto", IsAutoCreated = true });
            var basket = new Basket { Id = Guid.NewGuid(), UserId = source, Name = "Kit" };
            basket.AddItem(product.Id, 1);
            ctx.Baskets.Add(basket);
            ctx.BasketAlerts.Add(new BasketAlert
            {
                Id = Guid.NewGuid(), BasketId = basket.Id, UserId = source, TargetTotal = 200m,
                LastTriggeredAt = triggeredAt, TriggerCount = 4
            });
            ctx.Products.Add(product);
            ctx.ProductUrls.Add(url);
            ctx.ProductTags.Add(new ProductTag { ProductId = product.Id, TagId = tag.Id });
            ctx.PricePoints.Add(new PricePoint { Id = Guid.NewGuid(), ProductId = product.Id, ProductUrlId = url.Id, Price = 299m, Currency = "USD", RecordedAt = new DateTime(2026, 9, 20, 12, 30, 0, DateTimeKind.Utc) });
            ctx.Alerts.Add(TestEntityFactory.Alert(product.Id, source).WithTarget(250m).Build());
            ctx.ShippingRates.Add(new ShippingRate { Id = Guid.NewGuid(), UserId = source, Host = "shop.test", Amount = 4.99m, Currency = "EUR", FreeAbove = 29m });
            await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        BackupBundle bundle;
        await using (var ctx = fixture.CreateContext())
        {
            bundle = await new ExportBackup.Handler(ctx, TimeProvider.System, NullLogger<ExportBackup.Handler>.Instance)
                .Handle(new ExportBackup.Query(source), TestContext.Current.CancellationToken);
        }

        async Task<ImportBackup.Response> ImportAsync()
        {
            await using var ctx = fixture.CreateContext();
            return await new ImportBackup.Handler(ctx, Options.Create(new AlertSettings()), NullLogger<ImportBackup.Handler>.Instance)
                .Handle(new ImportBackup.Command(bundle) { UserId = target }, TestContext.Current.CancellationToken);
        }

        var first = await ImportAsync();
        var second = await ImportAsync();

        first.ProductsAdded.Should().Be(1);
        first.TagsAdded.Should().Be(1);
        second.ProductsAdded.Should().Be(0, "re-importing the same file must not duplicate anything");
        second.ProductsSkipped.Should().Be(1);
        second.TagsAdded.Should().Be(0);

        await using var verify = fixture.CreateContext();
        var imported = await verify.Products.Include(p => p.ProductTags).Include(p => p.Alerts)
            .SingleAsync(p => p.UserId == target, TestContext.Current.CancellationToken);
        (await verify.ShippingRates.SingleAsync(r => r.UserId == target, TestContext.Current.CancellationToken))
            .Should().Match<ShippingRate>(r => r.Host == "shop.test" && r.Amount == 4.99m && r.Currency == "EUR" && r.FreeAbove == 29m,
                "a re-import upserts on host, so the second pass leaves exactly one rate");
        imported.ProductTags.Should().ContainSingle();
        imported.Alerts.Should().ContainSingle(a => a.TargetPrice == 250m && a.UserId == target);
        (await verify.PricePoints.SingleAsync(pp => pp.ProductId == imported.Id, TestContext.Current.CancellationToken))
            .RecordedAt.Should().Be(new DateTime(2026, 9, 20, 12, 30, 0, DateTimeKind.Utc));
        (await verify.ProductUrls.SingleAsync(u => u.ProductId == imported.Id, TestContext.Current.CancellationToken))
            .LastSucceededAt.Should().Be(succeededAt);
        (await verify.BasketAlerts.SingleAsync(a => a.UserId == target, TestContext.Current.CancellationToken))
            .Should().Match<BasketAlert>(a => a.LastTriggeredAt == triggeredAt && a.TriggerCount == 4);
        (await verify.StoreConfigurations.SingleAsync(c => c.UserId == target, TestContext.Current.CancellationToken))
            .IsAutoCreated.Should().BeTrue();
    }

    [Fact]
    public async Task Import_WithDatesOfUnspecifiedKind_StoresThemAsUtc()
    {
        // A hand-edited file can drop the "Z"; Npgsql refuses such a DateTime for timestamptz.
        var target = Guid.NewGuid();
        await using (var ctx = fixture.CreateContext())
        {
            ctx.Users.Add(TestEntityFactory.User(target).Build());
            await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        var when = new DateTime(2026, 9, 19, 8, 0, 0, DateTimeKind.Unspecified);
        var productRef = Guid.NewGuid();
        var bundle = new BackupBundle(BackupBundle.FormatName, BackupBundle.CurrentVersion, DateTime.UtcNow, [],
            new BackupSettings(false, null, null, null, null, null, true, null), [], [], [],
            [
                new BackupProduct("P", null, null, null, "USD", "active", false, null, [], [], null,
                    [new BackupProductUrl(Guid.NewGuid(), $"https://shop.test/{Guid.NewGuid()}", null, null, "USD", null, "active", false, null, "auto", when)],
                    [], [], productRef)
            ],
            Baskets: [new BackupBasket("Kit", null, [new BackupBasketItem(productRef, 1)],
                [new BackupBasketAlert(10m, "USD", null, true, when, 1)])]);

        await using (var ctx = fixture.CreateContext())
        {
            await new ImportBackup.Handler(ctx, Options.Create(new AlertSettings()), NullLogger<ImportBackup.Handler>.Instance)
                .Handle(new ImportBackup.Command(bundle) { UserId = target }, TestContext.Current.CancellationToken);
        }

        await using var verify = fixture.CreateContext();
        var utc = DateTime.SpecifyKind(when, DateTimeKind.Utc);
        (await verify.ProductUrls.SingleAsync(u => u.Product.UserId == target, TestContext.Current.CancellationToken))
            .LastSucceededAt.Should().Be(utc);
        (await verify.BasketAlerts.SingleAsync(a => a.UserId == target, TestContext.Current.CancellationToken))
            .LastTriggeredAt.Should().Be(utc);
    }
}
