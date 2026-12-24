using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Ophi.Domain.Entities;
using Ophi.Domain.Enums;
using Ophi.Infrastructure.Metrics;
using Ophi.Infrastructure.Tests.Helpers;
using Ophi.TestHelpers;
using Prometheus;

namespace Ophi.Infrastructure.Tests.Metrics;

public class PriceMetricsCollectorTests : HandlerTestBase
{
    private readonly PriceMetricsCollector _collector;

    public PriceMetricsCollectorTests()
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => TestDbContextFactory.Attach(Connection));
        _collector = new PriceMetricsCollector(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            NullLogger<PriceMetricsCollector>.Instance);
    }

    [Fact]
    public async Task RefreshGaugesAsync_SkipsInactiveProducts()
    {
        var product = await AddProductAsync("Pending Product", ProductStatus.Pending);

        await _collector.RefreshGaugesAsync(TestContext.Current.CancellationToken);

        SeriesFor(AppMetrics.ProductPriceCurrent, product.Id).Should().BeEmpty();
        SeriesFor(AppMetrics.ProductPriceLowest, product.Id).Should().BeEmpty();
        SeriesFor(AppMetrics.ProductInfo, product.Id).Should().BeEmpty();
    }

    [Theory]
    [InlineData("pause")]
    [InlineData("delete")]
    public async Task RefreshGaugesAsync_ProductNoLongerTracked_RemovesItsSeries(string change)
    {
        var product = await AddProductAsync("Gone", ProductStatus.Active);
        var kept = await AddProductAsync("Kept", ProductStatus.Active);
        await _collector.RefreshGaugesAsync(TestContext.Current.CancellationToken);
        SeriesFor(AppMetrics.ProductPriceCurrent, product.Id).Should().ContainSingle();

        if (change == "pause") product.Pause();
        else DbContext.Products.Remove(product);
        await DbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        await _collector.RefreshGaugesAsync(TestContext.Current.CancellationToken);

        SeriesFor(AppMetrics.ProductPriceCurrent, product.Id).Should().BeEmpty();
        SeriesFor(AppMetrics.ProductPriceLowest, product.Id).Should().BeEmpty();
        SeriesFor(AppMetrics.ProductInfo, product.Id).Should().BeEmpty();
        SeriesFor(AppMetrics.ProductPriceCurrent, kept.Id).Should().ContainSingle();
    }

    [Fact]
    public async Task RefreshGaugesAsync_RenamedProduct_KeepsOnlyTheNewName()
    {
        var product = await AddProductAsync("Old name", ProductStatus.Active);
        await _collector.RefreshGaugesAsync(TestContext.Current.CancellationToken);

        product.Name = "New name";
        await DbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        await _collector.RefreshGaugesAsync(TestContext.Current.CancellationToken);

        SeriesFor(AppMetrics.ProductInfo, product.Id).Should().ContainSingle()
            .Which[1].Should().Be("New name");
    }

    [Fact]
    public async Task RefreshGaugesAsync_HistoryInAnotherCurrency_IsNotTheLowest()
    {
        var product = await AddProductAsync("Widget", ProductStatus.Active);
        DbContext.PricePoints.AddRange(
            new PricePoint { ProductId = product.Id, Price = 1m, Currency = "GBP", RecordedAt = DateTime.UtcNow },
            new PricePoint { ProductId = product.Id, Price = 8m, Currency = "USD", RecordedAt = DateTime.UtcNow });
        await DbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        await _collector.RefreshGaugesAsync(TestContext.Current.CancellationToken);

        AppMetrics.ProductPriceLowest.WithLabels(product.Id.ToString(), "unknown").Value.Should().Be(8);
    }

    [Fact]
    public async Task RefreshGaugesAsync_OnlyOtherCurrencyHistory_UsesCurrentPrice()
    {
        var product = await AddProductAsync("Widget", ProductStatus.Active);
        DbContext.PricePoints.Add(
            new PricePoint { ProductId = product.Id, Price = 1m, Currency = "GBP", RecordedAt = DateTime.UtcNow });
        await DbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        await _collector.RefreshGaugesAsync(TestContext.Current.CancellationToken);

        AppMetrics.ProductPriceLowest.WithLabels(product.Id.ToString(), "unknown").Value.Should().Be(10);
    }

    private static IEnumerable<string[]> SeriesFor(Gauge gauge, Guid productId) =>
        gauge.GetAllLabelValues().Where(labels => labels[0] == productId.ToString());

    private async Task<Product> AddProductAsync(string name, ProductStatus status)
    {
        var product = new Product
        {
            UserId = TestUserId,
            Name = name,
            Currency = "USD",
            CurrentPrice = 10m,
            Status = status
        };
        DbContext.Products.Add(product);
        await DbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        return product;
    }
}
