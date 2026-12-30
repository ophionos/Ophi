using Microsoft.EntityFrameworkCore;
using Ophi.Api.Common.Exceptions;
using Ophi.Api.Common.Extensions;
using Ophi.Api.Common.Helpers;
using Ophi.Domain.Entities;
using Ophi.Domain.Extensions;
using Ophi.Domain.Services;
using Ophi.Infrastructure.Persistence;
using Wolverine;

namespace Ophi.Api.Features.Products;

public static class GetProduct
{
    public static void MapGetProductEndpoint(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/v1/products/{id:guid}", async (Guid id, IMessageBus bus, HttpContext context) =>
        {
            var query = new Query(id, context.User.GetUserId());
            var result = await bus.InvokeAsync<Response>(query, context.RequestAborted);
            return Results.Ok(result);
        })
        .WithName("GetProduct")
        .WithTags("Products")
        .WithSummary("Get a product by ID")
        .WithDescription("Returns full product details including all URLs, price statistics (min, max, average over 90 days), custom fields, tags, alerts, and currency mismatch detection. Each URL carries shippingCost and landedPrice (price + the user's shipping rate for its site; both null when the rate is in another currency, as rates are never converted). landedPrice/shippingCost/landedHost on the product are the cheapest landed price over the URLs that set the headline price.")
        .Produces<Response>(200)
        .RequireAuthorization();
    }

    public record Query(Guid ProductId, Guid UserId);

    public record Response(
         Guid Id,
        string Name,
        string Url,
        string? ImageUrl,
        decimal? CurrentPrice,
        decimal? PreviousPrice,
        decimal? PriceChange,
        string Currency,
        DateTime? LastChecked,
        string Status,
        bool IsFavourite,
        Guid? ComparisonGroupId,
        bool HasCurrencyMismatch,
        bool IsOutOfStock,
        StatisticsDto Statistics,
        List<AlertDto> Alerts,
        List<TagDto> Tags,
        List<ProductUrlDto> Urls,
        List<CustomFieldDto> CustomFields,
        int? CheckIntervalMinutes = null,
        bool HasPriceAnomaly = false,
        decimal? LandedPrice = null,
        decimal? ShippingCost = null,
        string? LandedHost = null
    );

    public record ProductUrlDto(
        Guid Id,
        string Url,
        string? AffiliateUrl,
        string? StoreId,
        decimal? CurrentPrice,
        string Currency,
        DateTime? LastCheckedAt,
        string? LastError,
        int FailureCount,
        string Status,
        string? SuspiciousReason,
        bool IsOutOfStock,
        decimal? ShippingCost = null,
        decimal? LandedPrice = null
    );

    public record StatisticsDto( decimal Min, decimal Max, decimal Average, decimal? Current);

    /// <param name="Currency">
    /// Denomination of <paramref name="TargetPrice"/>, which is not necessarily the product's current
    /// currency — the client must format the target with this, not with the product's.
    /// </param>
    /// <param name="HasCurrencyMismatch">
    /// True when the target can no longer be compared against the product's price because the two are
    /// in different currencies. Such an alert is dormant and will not fire until they agree again.
    /// </param>
    /// <param name="ReferencePrice">See <see cref="Alerts.GetAlerts.Dto"/>.</param>
    public record AlertDto(
        Guid Id,
        decimal TargetPrice,
        string Condition,
        bool Active,
        DateTime? LastTriggered,
        string Currency,
        bool HasCurrencyMismatch,
        decimal? ReferencePrice,
        bool InStockOnly);

    public record TagDto( Guid Id, string Name, string Color);

    public class Handler(OphiDbContext dbContext, TimeProvider timeProvider, ILogger<Handler> logger)
    {
        public async Task<Response> Handle(Query request, CancellationToken cancellationToken)
        {
            var product = await dbContext.Products
                .AsNoTracking()
                .AsSplitQuery()
                .Include(p => p.ProductUrls)
                .Include(p => p.Alerts)
                .Include(p => p.ProductTags)
                .ThenInclude(pt => pt.Tag)
                .FirstOrDefaultAsync(p => p.Id == request.ProductId && p.UserId == request.UserId, cancellationToken);

            if (product == null)
            {
                logger.LogWarning("Product {ProductId} not found for user {UserId}", request.ProductId, request.UserId);
                throw new NotFoundException("Product not found");
            }

            var statistics = await LoadStatisticsAsync(product, cancellationToken);

            // Map alerts
            var alerts = product.Alerts
                .Select(a => new AlertDto(
                    a.Id,
                    a.TargetPrice,
                    a.Condition.ToApiString(),
                    a.IsActive,
                    a.LastTriggeredAt,
                    a.Currency,
                    a.HasCurrencyMismatch(product.Currency),
                    Alert.ShownReference(a.Condition, a.ReferencePrice, a.Currency, product.Currency),
                    a.InStockOnly
                ))
                .ToList();

            // Map tags
            var tags = product.ProductTags
                .Select(pt => new TagDto(pt.Tag.Id, pt.Tag.Name, pt.Tag.Color))
                .ToList();

            var affiliates = await AffiliateUrlResolver.LoadAsync(dbContext, request.UserId, cancellationToken);
            var rateFor = await ShippingRateLookup.LoadAsync(dbContext, request.UserId, cancellationToken);

            // Map product URLs
            var urls = product.ProductUrls
                .Select(pu =>
                {
                    var landed = LandedPrice.ForUrl(pu, rateFor);
                    return new ProductUrlDto(
                        pu.Id, pu.Url, affiliates.Resolve(pu.Url, pu.StoreId), pu.StoreId, pu.CurrentPrice,
                        pu.Currency, pu.LastCheckedAt, pu.LastError, pu.FailureCount,
                        pu.Status.ToApiString(), pu.SuspiciousReason, pu.IsOutOfStock,
                        landed.Shipping, landed.Price);
                })
                .ToList();
            var productLanded = LandedPrice.ForProduct(product, rateFor);

            // Detect currency mismatch across tracked URLs (only compare URLs that have been scraped)
            var hasCurrencyMismatch = product.ProductUrls
                .Where(pu => pu.LastCheckedAt != null)
                .Select(pu => pu.Currency)
                .Distinct()
                .Count() > 1;

            // Calculate price change percentage
            decimal? priceChange = null;
            if (product is { CurrentPrice: not null, PreviousPrice: not null and not 0 })
            {
                priceChange = Math.Round(
                    (product.CurrentPrice.Value - product.PreviousPrice.Value) / product.PreviousPrice.Value * 100,
                    2
                );
            }

            var firstUrl = product.GetPrimaryUrl();
            var lastChecked = product.ProductUrls.Count != 0 ? product.ProductUrls.Max(pu => pu.LastCheckedAt) : null;

            // Product-level OOS: all URLs are out of stock
            var isOutOfStock = product.ProductUrls.Count > 0 && product.ProductUrls.All(pu => pu.IsOutOfStock);

            return new Response(
                product.Id,
                product.Name,
                firstUrl?.Url ?? "",
                product.ImageUrl,
                product.CurrentPrice,
                product.PreviousPrice,
                priceChange,
                product.Currency,
                lastChecked,
                product.Status.ToApiString(),
                product.IsFavourite,
                product.ComparisonGroupId,
                hasCurrencyMismatch,
                isOutOfStock,
                statistics,
                alerts,
                tags,
                urls,
                product.CustomFields.Select(cf => new CustomFieldDto(cf.Name, cf.Value)).ToList(),
                product.CheckIntervalMinutes,
                product.HasPriceAnomaly,
                productLanded?.Price,
                productLanded?.Shipping,
                productLanded?.Host
            );
        }

        /// <summary>
        /// Over the last <see cref="GetProducts.RangeDays"/> days, in the product's own currency. Min and max are
        /// those of the product price, as in the watchlist's range; the average is over every price a store had.
        /// </summary>
        private async Task<StatisticsDto> LoadStatisticsAsync(Product product, CancellationToken cancellationToken)
        {
            var now = timeProvider.GetUtcNow().UtcDateTime;
            var from = now.AddDays(-GetProducts.RangeDays);
            var urls = (await PriceSeriesLoader.LoadAsync(dbContext, [product], from, cancellationToken))[product.Id];

            if (PriceSeries.Range(urls, product.Currency, from, now) is not var (min, max))
                return new StatisticsDto(0, 0, 0, product.CurrentPrice);

            var prices = urls.Select(u => PriceSeries.MinAt([u], product.Currency, from)).OfType<decimal>()
                .Concat(urls.SelectMany(u => u.Points)
                    .Where(p => p.At > from && string.Equals(p.Currency, product.Currency, StringComparison.OrdinalIgnoreCase))
                    .Select(p => p.Price));
            var current = product.CurrentPrice;
            return new StatisticsDto(
                Math.Min(min, current ?? min), Math.Max(max, current ?? max), Math.Round(prices.Average(), 2), current);
        }
    }
}
