using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Ophi.Api.Common.Exceptions;
using Ophi.Api.Features.Products;
using Ophi.Infrastructure.Settings;
using Ophi.TestHelpers;
using Wolverine;

namespace Ophi.Postgres.Tests;

/// <summary>Parallel requests for one URL: the per-user lock leaves exactly one product.</summary>
[Collection("Postgres")]
public class ConcurrentAddTests(PostgresFixture fixture)
{
    private const int Parallel = 8;

    [Fact]
    public async Task AddProduct_ParallelCallsForOneUrl_CreateOneProductAndConflictTheRest()
    {
        var userId = await SeedUserAsync();
        var url = $"https://shop.test/{Guid.NewGuid()}";

        var outcomes = await Task.WhenAll(Enumerable.Range(0, Parallel).Select(_ => Task.Run(async () =>
        {
            await using var ctx = fixture.CreateContext();
            var handler = new AddProduct.Handler(ctx, Mock.Of<IMessageBus>(), NullLogger<AddProduct.Handler>.Instance);
            try
            {
                await handler.Handle(new AddProduct.Command(url) { UserId = userId }, TestContext.Current.CancellationToken);
                return true;
            }
            catch (ConflictException)
            {
                return false;
            }
        })));

        outcomes.Count(added => added).Should().Be(1);
        await using var check = fixture.CreateContext();
        (await check.Products.CountAsync(p => p.UserId == userId, TestContext.Current.CancellationToken)).Should().Be(1);
    }

    [Fact]
    public async Task ImportProducts_ParallelCallsWithOneFile_AddTheRowOnce()
    {
        var userId = await SeedUserAsync();
        var rows = new[] { new ImportProducts.ImportRow(2, $"https://shop.test/{Guid.NewGuid()}", "Widget", null, "new-tag") };

        var added = await Task.WhenAll(Enumerable.Range(0, Parallel).Select(_ => Task.Run(async () =>
        {
            await using var ctx = fixture.CreateContext();
            var handler = new ImportProducts.Handler(ctx, Mock.Of<IMessageBus>(), Options.Create(new AlertSettings()),
                NullLogger<ImportProducts.Handler>.Instance);
            var result = await handler.Handle(new ImportProducts.Command(rows) { UserId = userId }, TestContext.Current.CancellationToken);
            return result.Added;
        })));

        added.Sum().Should().Be(1);
    }

    private async Task<Guid> SeedUserAsync()
    {
        var userId = Guid.NewGuid();
        await using var ctx = fixture.CreateContext();
        ctx.Users.Add(TestEntityFactory.User(userId).Build());
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);
        return userId;
    }
}
