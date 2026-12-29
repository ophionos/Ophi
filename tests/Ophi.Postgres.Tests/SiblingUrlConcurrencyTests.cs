using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Ophi.Domain.Messages.Commands;
using Ophi.Infrastructure.Scraping;
using Ophi.Infrastructure.Webhooks;
using Ophi.TestHelpers;
using Ophi.Worker.Handlers;
using Ophi.Worker.Settings;
using Wolverine;

namespace Ophi.Postgres.Tests;

/// <summary>
/// Two URLs of one product are scraped in parallel and each aggregates over the other's saved price. Only
/// Postgres has the row lock that puts them in order, so the SQLite tier cannot cover this.
/// </summary>
[Collection("Postgres")]
public class SiblingUrlConcurrencyTests(PostgresFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CheckProductPrice_WhileASiblingSaves_WaitsAndKeepsTheLowerPrice()
    {
        var userId = Guid.NewGuid();
        var product = TestEntityFactory.Product(userId).Named("Two stores").Priced(100m).Build();
        var urlA = TestEntityFactory.ProductUrl(product.Id).WithUrl("https://a.example/p").Priced(100m).Build();
        var urlB = TestEntityFactory.ProductUrl(product.Id).WithUrl("https://b.example/p").Priced(100m).Build();
        await using (var seed = fixture.CreateContext())
        {
            seed.Users.Add(TestEntityFactory.User(userId).Build());
            seed.AddRange(product, urlA, urlB);
            await seed.SaveChangesAsync(Ct);
        }

        // The check of A holds the product and has not committed yet.
        await using var ctxA = fixture.CreateContext();
        await using var transaction = await ctxA.Database.BeginTransactionAsync(Ct);
        await ctxA.Database.ExecuteSqlAsync($"""SELECT 1 FROM "Products" WHERE "Id" = {product.Id} FOR UPDATE""", Ct);

        var scraper = new Mock<IScrapingService>();
        scraper.Setup(s => s.ScrapeProductAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ScrapingResult { Success = true, Price = 95m, Currency = product.Currency });
        await using var ctxB = fixture.CreateContext();
        var checkB = CheckProductPriceHandler.HandleAsync(
            new CheckProductUrlPriceCommand(urlB.Id), ctxB, scraper.Object, Options.Create(new WorkerSettings()),
            Mock.Of<IWebhookDispatchService>(), TimeProvider.System, Mock.Of<IMessageBus>(), NullLogger.Instance, Ct);
        await Task.WhenAny(checkB, Task.Delay(500, Ct));
        checkB.IsCompleted.Should().BeFalse("B must wait for A's result");

        (await ctxA.ProductUrls.SingleAsync(u => u.Id == urlA.Id, Ct)).RecordSuccessfulScrape(80m, null, DateTime.UtcNow);
        (await ctxA.Products.SingleAsync(p => p.Id == product.Id, Ct)).CurrentPrice = 80m;
        await ctxA.SaveChangesAsync(Ct);
        await transaction.CommitAsync(Ct);

        (await checkB)!.NewPrice.Should().Be(80m);
        await using var verify = fixture.CreateContext();
        (await verify.Products.SingleAsync(p => p.Id == product.Id, Ct)).CurrentPrice.Should().Be(80m);
        (await verify.ProductUrls.SingleAsync(u => u.Id == urlB.Id, Ct)).CurrentPrice.Should().Be(95m);
    }
}
