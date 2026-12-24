using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Ophi.Domain.Enums;
using Ophi.Domain.Messages.Commands;
using Ophi.Infrastructure.Scraping;
using Ophi.Infrastructure.Scraping.Adapters;
using Ophi.TestHelpers;
using Ophi.Worker.Handlers;
using Wolverine;

namespace Ophi.Postgres.Tests;

/// <summary>
/// A scraped value that does not fit its column must not cost the user the product. SQLite ignores
/// varchar limits, so only this tier sees the save fail.
/// </summary>
[Collection("Postgres")]
public class ScrapeColumnBoundsTests(PostgresFixture fixture)
{
    private async Task<(Guid UserId, Guid ProductId, Guid UrlId)> SeedPendingAsync()
    {
        var userId = Guid.NewGuid();
        var product = TestEntityFactory.Product(userId).WithStatus(ProductStatus.Pending).Build();
        var url = TestEntityFactory.ProductUrl(product.Id).WithUrl($"https://{new string('s', 55)}.example/{Guid.NewGuid():N}").Build();
        await using var ctx = fixture.CreateContext();
        ctx.Users.Add(TestEntityFactory.User(userId).Build());
        ctx.Products.Add(product);
        ctx.ProductUrls.Add(url);
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);
        return (userId, product.Id, url.Id);
    }

    private async Task HandleAsync(Guid urlId, ScrapingResult result, AutoCreateStoreResult? analysis = null)
    {
        var scraper = new Mock<IScrapingService>();
        scraper.Setup(s => s.ScrapeProductAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);
        var autoStore = new Mock<IAutoCreateStoreService>();
        autoStore.Setup(s => s.AnalyzeHtmlAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(analysis);
        await using var ctx = fixture.CreateContext();
        await ScrapeNewProductHandler.HandleAsync(new ScrapeProductUrlCommand(urlId), ctx, scraper.Object, autoStore.Object,
            Mock.Of<IStoreConfigProvider>(), Microsoft.Extensions.Options.Options.Create(new Ophi.Worker.Settings.WorkerSettings()), TimeProvider.System, Mock.Of<IMessageBus>(), NullLogger.Instance, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task FirstScrape_AutoStoreThatDoesNotFit_StillActivatesTheProduct()
    {
        var (userId, productId, urlId) = await SeedPendingAsync();

        await HandleAsync(urlId,
            new ScrapingResult { Success = true, Name = "Shoe", Price = 10m, Currency = "USD", StoreId = "generic", FetchedHtml = "<html/>" },
            new AutoCreateStoreResult { Domain = $"{new string('s', 55)}.example", StoreName = new string('n', 150), Selectors = new StoreSelectorConfig { PriceSelectors = [".p"], NameSelectors = ["h1"], ImageSelectors = ["img"] } });

        await using var ctx = fixture.CreateContext();
        var product = await ctx.Products.SingleAsync(p => p.Id == productId, TestContext.Current.CancellationToken);
        product.Status.Should().Be(ProductStatus.Active);
        product.CurrentPrice.Should().Be(10m);
        (await ctx.StoreConfigurations.AnyAsync(s => s.UserId == userId, TestContext.Current.CancellationToken)).Should().BeFalse();
    }

    [Fact]
    public async Task FirstScrape_WhenTheResultCannotBeSaved_RecordsTheErrorOnTheProduct()
    {
        var (_, productId, urlId) = await SeedPendingAsync();

        var act = () => HandleAsync(urlId,
            new ScrapingResult { Success = true, Name = new string('x', 900), Price = 10m, Currency = "USD", StoreId = "amazon" });

        await act.Should().ThrowAsync<DbUpdateException>();
        await using var ctx = fixture.CreateContext();
        (await ctx.Products.SingleAsync(p => p.Id == productId, TestContext.Current.CancellationToken)).Status.Should().Be(ProductStatus.Error);
        (await ctx.ProductUrls.SingleAsync(u => u.Id == urlId, TestContext.Current.CancellationToken)).LastError.Should().NotBeNullOrEmpty();
    }
}
