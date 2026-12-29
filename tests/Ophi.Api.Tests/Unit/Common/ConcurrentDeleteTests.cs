using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Ophi.Api.Features.ApiKeys;
using Ophi.Api.Features.Baskets;
using Ophi.Api.Features.Comparisons;
using Ophi.Api.Features.Products;
using Ophi.Api.Features.Shipping;
using Ophi.Api.Features.Stores;
using Ophi.Api.Features.Tags;
using Ophi.Api.Features.Webhooks;
using Ophi.Domain.Entities;
using Ophi.Infrastructure.Persistence;
using Ophi.Infrastructure.Scraping.Adapters;
using Ophi.TestHelpers;

namespace Ophi.Api.Tests.Unit.Common;

/// <summary>Two parallel deletes: the one that loses the race finds its row gone at save time.</summary>
public sealed class ConcurrentDeleteTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly OphiDbContext _seed;
    private readonly OphiDbContext _racing;
    private readonly Guid _userId = Guid.NewGuid();

    public ConcurrentDeleteTests()
    {
        (_seed, _connection) = TestDbContextFactory.Create();
        _racing = new OphiDbContext(new DbContextOptionsBuilder<OphiDbContext>()
            .UseSqlite(_connection)
            .AddInterceptors(new DeleteFirst(_connection))
            .Options);
        _seed.Users.Add(new User { Id = _userId, Email = "test@example.com", Name = "Test", PasswordHash = "hash" });
        _seed.SaveChanges();
    }

    [Fact]
    public async Task DeleteProduct_WhenAlreadyGone_Succeeds()
    {
        var product = TestEntityFactory.Product(_userId).Named("Thing").Build();
        await SeedAsync(product);

        await new DeleteProduct.Handler(_racing, NullLogger<DeleteProduct.Handler>.Instance)
            .Handle(new DeleteProduct.Command(product.Id, _userId), TestContext.Current.CancellationToken);

        (await _seed.Products.AnyAsync(TestContext.Current.CancellationToken)).Should().BeFalse();
    }

    [Fact]
    public async Task DeleteTag_WhenAlreadyGone_Succeeds()
    {
        var tag = new Tag { Id = Guid.NewGuid(), UserId = _userId, Name = "t", Color = "#112233" };
        await SeedAsync(tag);

        await new DeleteTag.Handler(_racing, NullLogger<DeleteTag.Handler>.Instance)
            .Handle(new DeleteTag.Command(tag.Id, _userId), TestContext.Current.CancellationToken);

        (await _seed.Tags.AnyAsync(TestContext.Current.CancellationToken)).Should().BeFalse();
    }

    [Fact]
    public async Task DeleteBasket_WhenAlreadyGone_Succeeds()
    {
        var basket = new Basket { Id = Guid.NewGuid(), UserId = _userId, Name = "b" };
        await SeedAsync(basket);

        await new DeleteBasket.Handler(_racing, NullLogger<DeleteBasket.Handler>.Instance)
            .Handle(new DeleteBasket.Command(basket.Id, _userId), TestContext.Current.CancellationToken);

        (await _seed.Baskets.AnyAsync(TestContext.Current.CancellationToken)).Should().BeFalse();
    }

    [Fact]
    public async Task DeleteWebhookTarget_WhenAlreadyGone_Succeeds()
    {
        var target = new WebhookTarget { Id = Guid.NewGuid(), UserId = _userId, Name = "w", Url = "https://hooks.example/x" };
        await SeedAsync(target);

        await new DeleteWebhookTarget.Handler(_racing, NullLogger<DeleteWebhookTarget.Handler>.Instance)
            .Handle(new DeleteWebhookTarget.Command(target.Id, _userId), TestContext.Current.CancellationToken);

        (await _seed.WebhookTargets.AnyAsync(TestContext.Current.CancellationToken)).Should().BeFalse();
    }

    [Fact]
    public async Task DeleteApiKey_WhenAlreadyGone_Succeeds()
    {
        var key = new ApiKey { Id = Guid.NewGuid(), UserId = _userId, Name = "k", KeyHash = "h" };
        await SeedAsync(key);

        await new DeleteApiKey.Handler(_racing, NullLogger<DeleteApiKey.Handler>.Instance)
            .Handle(new DeleteApiKey.Command(key.Id, _userId), TestContext.Current.CancellationToken);

        (await _seed.ApiKeys.AnyAsync(TestContext.Current.CancellationToken)).Should().BeFalse();
    }

    [Fact]
    public async Task DeleteComparisonGroup_WhenAlreadyGone_Succeeds()
    {
        var group = new ComparisonGroup { Id = Guid.NewGuid(), UserId = _userId, Name = "g" };
        await SeedAsync(group);

        await new DeleteComparisonGroup.Handler(_racing, NullLogger<DeleteComparisonGroup.Handler>.Instance)
            .Handle(new DeleteComparisonGroup.Command(group.Id, _userId), TestContext.Current.CancellationToken);

        (await _seed.ComparisonGroups.AnyAsync(TestContext.Current.CancellationToken)).Should().BeFalse();
    }

    [Fact]
    public async Task DeleteShippingRate_WhenAlreadyGone_Succeeds()
    {
        var rate = new ShippingRate { Id = Guid.NewGuid(), UserId = _userId, Host = "shop.example", Currency = "EUR" };
        await SeedAsync(rate);

        await new DeleteShippingRate.Handler(_racing, NullLogger<DeleteShippingRate.Handler>.Instance)
            .Handle(new DeleteShippingRate.Command("shop.example", _userId), TestContext.Current.CancellationToken);

        (await _seed.ShippingRates.AnyAsync(TestContext.Current.CancellationToken)).Should().BeFalse();
    }

    [Fact]
    public async Task DeleteStore_WhenAlreadyGone_Succeeds()
    {
        var store = new StoreConfiguration { Id = Guid.NewGuid(), UserId = _userId, StoreId = "s", Name = "s" };
        await SeedAsync(store);

        await new DeleteStore.Handler(_racing, new CodeStoreConfigProvider(), NullLogger<DeleteStore.Handler>.Instance)
            .Handle(new DeleteStore.Command(store.Id, _userId), TestContext.Current.CancellationToken);

        (await _seed.StoreConfigurations.AnyAsync(TestContext.Current.CancellationToken)).Should().BeFalse();
    }

    private async Task SeedAsync(object entity)
    {
        _seed.Add(entity);
        await _seed.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    public void Dispose()
    {
        _racing.Dispose();
        _seed.Dispose();
        _connection.Dispose();
    }

    /// <summary>Deletes the rows about to be deleted through another context, as the winner of the race would.</summary>
    private sealed class DeleteFirst(SqliteConnection connection) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var doomed = eventData.Context!.ChangeTracker.Entries()
                .Where(e => e.State == EntityState.Deleted)
                .Select(e => e.OriginalValues.ToObject())
                .ToList();
            await using var winner = TestDbContextFactory.Attach(connection);
            winner.RemoveRange(doomed);
            await winner.SaveChangesAsync(cancellationToken);
            return result;
        }
    }
}
