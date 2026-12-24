using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Ophi.Api.Features.Products;
using Ophi.Domain.Entities;
using Ophi.Domain.Enums;
using Ophi.Infrastructure.Persistence;
using Ophi.TestHelpers;

namespace Ophi.Postgres.Tests;

/// <summary>
/// The watchlist's 7-day change and real low (#152) are correlated subqueries in SQL. They must
/// translate on Postgres and give the same rows as the values the list reports.
/// </summary>
[Collection("Postgres")]
public class WatchlistQueryTests(PostgresFixture fixture)
{
    private readonly Guid _userId = Guid.NewGuid();
    private readonly DateTime _now = DateTime.UtcNow;

    private void AddProduct(OphiDbContext ctx, string name, (int DaysAgo, decimal Price)[] a, (int DaysAgo, decimal Price)[]? b = null,
        ProductUrlStatus bStatus = ProductUrlStatus.Active)
    {
        var product = TestEntityFactory.Product(_userId).Named(name).WithCurrency("EUR").Build();
        ctx.Products.Add(product);
        foreach (var (points, status) in new[] { (a, ProductUrlStatus.Active), (b, bStatus) })
        {
            if (points is null) continue;
            var url = new ProductUrl
            {
                Id = Guid.NewGuid(), ProductId = product.Id, Url = $"https://{Guid.NewGuid():N}.example/p",
                Currency = "EUR", Status = status, CurrentPrice = points[^1].Price
            };
            ctx.ProductUrls.Add(url);
            product.ProductUrls.Add(url);
            foreach (var (daysAgo, price) in points)
            {
                ctx.PricePoints.Add(new PricePoint
                {
                    Id = Guid.NewGuid(), ProductId = product.Id, ProductUrlId = url.Id, Price = price,
                    Currency = "EUR", RecordedAt = _now.Date.AddDays(-daysAgo).AddMinutes(30)
                });
            }
        }
        product.CurrentPrice = product.ProductUrls.Where(u => u.Status != ProductUrlStatus.Paused).Min(u => u.CurrentPrice);
    }

    private async Task<GetProducts.Response> List(GetProducts.Query query)
    {
        await using var ctx = fixture.CreateContext();
        return await new GetProducts.Handler(ctx, TimeProvider.System, NullLogger<GetProducts.Handler>.Instance)
            .Handle(query, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Change7d_FilterCountAndSort_AgreeWithTheReportedValues()
    {
        await using (var ctx = fixture.CreateContext())
        {
            ctx.Users.Add(TestEntityFactory.User(_userId).Build());
            AddProduct(ctx, "Big drop", [(20, 100m), (2, 50m)]);
            AddProduct(ctx, "Small drop", [(20, 100m), (2, 90m)]);
            AddProduct(ctx, "Rise", [(20, 100m), (2, 150m)]);
            AddProduct(ctx, "New cheaper store", [(20, 20m)], [(2, 15m)]);
            AddProduct(ctx, "Paused cheaper store", [(20, 20m), (2, 18m)], [(20, 10m)], ProductUrlStatus.Paused);
            AddProduct(ctx, "Young", [(5, 20m), (1, 15m)]);
            await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var all = await List(new GetProducts.Query(_userId, PageSize: 50));
        var drops = await List(new GetProducts.Query(_userId, PriceDrop: true, PageSize: 50));
        var sorted = await List(new GetProducts.Query(_userId, SortBy: "pricechange", SortDirection: "asc", PageSize: 50));

        all.Items.ToDictionary(i => i.Name, i => i.Change7d).Should().BeEquivalentTo(new Dictionary<string, decimal?>
        {
            ["Big drop"] = -50m,
            ["Small drop"] = -10m,
            ["Rise"] = 50m,
            ["New cheaper store"] = 0m,
            ["Paused cheaper store"] = -10m,
            ["Young"] = null
        });
        var expectedDrops = all.Items.Where(i => i.Change7d < 0).Select(i => i.Name).ToList();
        drops.Items.Select(i => i.Name).Should().BeEquivalentTo(expectedDrops);
        all.PriceDropCount.Should().Be(expectedDrops.Count);
        // Postgres sorts NULL last on ascending order.
        sorted.Items.Select(i => i.Name).Take(5).Should().Equal(
            all.Items.Where(i => i.Change7d != null).OrderBy(i => i.Change7d).ThenBy(i => i.Id).Select(i => i.Name));
    }

    [Fact]
    public async Task RealLow_FilterAndCount_ApplyTheHistoryGuard()
    {
        await using (var ctx = fixture.CreateContext())
        {
            ctx.Users.Add(TestEntityFactory.User(_userId).Build());
            AddProduct(ctx, "Ten days at its low", [(10, 30m), (2, 20m)]);
            AddProduct(ctx, "Stable", [(40, 20m)]);
            AddProduct(ctx, "Forty days at its low", [(40, 30m), (2, 20m)]);
            AddProduct(ctx, "Held low", [(120, 15m), (60, 25m), (2, 18m)]);
            await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var all = await List(new GetProducts.Query(_userId, IncludeSparkline: true, PageSize: 50));
        var lows = await List(new GetProducts.Query(_userId, AtLowest: true, PageSize: 50));

        lows.Items.Select(i => i.Name).Should().Equal("Forty days at its low");
        all.AtLowestCount.Should().Be(1);
        all.Items.Single(i => i.Name == "Held low").PriceMin.Should().Be(15m);
        all.Items.Single(i => i.Name == "Stable").Sparkline.Should().HaveCount(GetProducts.SparklineDays);
    }

    [Theory]
    [InlineData("pricechange")]
    [InlineData("price")]
    [InlineData("lastchecked")]
    public async Task DescendingSort_PutsProductsWithoutAValueLast(string sortBy)
    {
        // Postgres sorts NULL first on DESC (SQLite last), so page 1 of "biggest rise" was blank rows.
        await using (var ctx = fixture.CreateContext())
        {
            ctx.Users.Add(TestEntityFactory.User(_userId).Build());
            AddProduct(ctx, "Has values", [(20, 100m), (2, 150m)]);
            ctx.Products.Add(TestEntityFactory.Product(_userId).Named("Empty").WithCurrency("EUR").Build());
            await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);
            foreach (var url in ctx.ProductUrls.Where(u => u.Product.UserId == _userId)) url.MarkChecked(_now);
            await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var result = await List(new GetProducts.Query(_userId, SortBy: sortBy, SortDirection: "desc"));

        result.Items.Select(i => i.Name).Should().Equal("Has values", "Empty");
    }

    [Fact]
    public async Task AtLowest_CheaperStorePausedLongAgo_IsStillALow()
    {
        await using (var ctx = fixture.CreateContext())
        {
            ctx.Users.Add(TestEntityFactory.User(_userId).Build());
            AddProduct(ctx, "Low now", [(200, 100m), (2, 80m)], [(200, 50m)], ProductUrlStatus.Paused);
            await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        (await List(new GetProducts.Query(_userId, AtLowest: true))).Items.Should().ContainSingle();
    }

    [Fact]
    public async Task AtLowest_RandomHistories_MatchTheRuleComputedInMemory()
    {
        var ct = TestContext.Current.CancellationToken;
        var random = new Random(152);
        var expected = new List<string>();
        await using (var ctx = fixture.CreateContext())
        {
            ctx.Users.Add(TestEntityFactory.User(_userId).Build());
            for (var n = 0; n < 400; n++)
            {
                var product = TestEntityFactory.Product(_userId).Named($"P{n}").WithCurrency("EUR").Build();
                product.CurrentPrice = random.Next(15) == 0 ? null : random.Next(2, 6);
                ctx.Products.Add(product);

                var urls = Enumerable.Range(0, random.Next(1, 4)).Select(_ => new ProductUrl
                {
                    Id = Guid.NewGuid(), ProductId = product.Id, Url = $"https://{Guid.NewGuid():N}.example/p", Currency = "EUR",
                    Status = random.Next(4) == 0 ? ProductUrlStatus.Paused : ProductUrlStatus.Active, IsOutOfStock = random.Next(6) == 0
                }).ToList();
                ctx.ProductUrls.AddRange(urls);

                // The null URL stands for the history of deleted URLs. Distinct minutes: no two points at one instant.
                var points = Enumerable.Range(0, random.Next(0, 9)).Select(minute => new PricePoint
                {
                    Id = Guid.NewGuid(), ProductId = product.Id,
                    ProductUrlId = random.Next(5) == 0 ? null : urls[random.Next(urls.Count)].Id,
                    Price = random.Next(3, 8), Currency = random.Next(6) == 0 ? "USD" : "EUR",
                    RecordedAt = _now.Date.AddDays(-random.Next(1, 200)).AddMinutes(minute)
                }).ToList();
                ctx.PricePoints.AddRange(points);

                if (IsAtRealLow(product, urls, points)) expected.Add(product.Name);
            }
            await ctx.SaveChangesAsync(ct);
        }

        var pages = new List<GetProducts.Response>();
        for (var page = 1; page <= 4; page++)
            pages.Add(await List(new GetProducts.Query(_userId, AtLowest: true, Page: page, PageSize: 100)));

        expected.Count.Should().BeInRange(50, 300, "otherwise the comparison proves little");
        pages.SelectMany(p => p.Items).Select(i => i.Name).Should().BeEquivalentTo(expected);
        pages[0].AtLowestCount.Should().Be(expected.Count);
    }

    // The rule of GetProducts.AtRealLow, in plain steps.
    private bool IsAtRealLow(Product product, List<ProductUrl> urls, List<PricePoint> points)
    {
        var windowStart = _now.AddDays(-GetProducts.RangeDays);
        var prices = new List<decimal>();
        foreach (var url in points.GroupBy(p => p.ProductUrlId))
        {
            var inWindow = url.Where(p => p.RecordedAt >= windowStart).ToList();
            var live = urls.Any(u => u.Id == url.Key && u.Status != ProductUrlStatus.Paused && !u.IsOutOfStock);
            var held = url.Where(p => p.RecordedAt < windowStart).MaxBy(p => p.RecordedAt);
            if (held != null && (live || inWindow.Count > 0)) inWindow.Add(held);
            prices.AddRange(inWindow.Where(p => p.Currency == product.Currency).Select(p => p.Price));
        }

        return product.CurrentPrice is { } current
            && points.Any(p => p.RecordedAt <= _now.AddDays(-GetProducts.RealLowMinDays))
            && prices.Any(p => p != current) && prices.All(p => p >= current);
    }

    [Fact]
    public async Task List_ProductsWithALongHistory_AnswersInTime()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = fixture.CreateContext();
        ctx.Users.Add(TestEntityFactory.User(_userId).Build());
        for (var n = 0; n < 40; n++) AddProduct(ctx, $"P{n}", [(100, 20m)], [(100, 21m)]);
        await ctx.SaveChangesAsync(ct);
        // 2,500 points per URL before the 90-day window. Work that grows with the square of them does not fit the timeout.
        await ctx.Database.ExecuteSqlAsync($"""
            INSERT INTO "PricePoints" ("Id", "Price", "Currency", "RecordedAt", "ProductId", "ProductUrlId", "CreatedAt", "UpdatedAt")
            SELECT gen_random_uuid(), 30 + n % 5, 'EUR', now() - interval '101 days' - n * interval '10 minutes', u."ProductId", u."Id", now(), now()
            FROM "ProductUrls" u JOIN "Products" p ON p."Id" = u."ProductId", generate_series(1, 2500) n
            WHERE p."UserId" = {_userId}
            """, ct);
        await ctx.Database.ExecuteSqlAsync($"ANALYZE \"PricePoints\"", ct);
        ctx.Database.SetCommandTimeout(5);

        var result = await new GetProducts.Handler(ctx, TimeProvider.System, NullLogger<GetProducts.Handler>.Instance)
            .Handle(new GetProducts.Query(_userId, IncludeSparkline: true), ct);

        result.ProductCount.Should().Be(40);
    }
}
