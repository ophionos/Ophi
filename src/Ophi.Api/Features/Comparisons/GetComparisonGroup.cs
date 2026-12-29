using Microsoft.EntityFrameworkCore;
using Ophi.Api.Common.Exceptions;
using Ophi.Api.Common.Extensions;
using Ophi.Api.Common.Helpers;
using Ophi.Api.Features.Products;
using Ophi.Domain.Extensions;
using Ophi.Domain.Services;
using Ophi.Infrastructure.Persistence;
using Wolverine;

namespace Ophi.Api.Features.Comparisons;

public static class GetComparisonGroup
{
    public record Query(Guid GroupId, Guid UserId, int Days = 30);

    public record Response(
        Guid Id,
        string Name,
        string? Description,
        List<ProductDto> Products,
        Guid? BestPriceProductId,
        decimal? BestPrice,
        DateTime UpdatedAt,
        Guid? BestLandedProductId = null,
        decimal? BestLandedPrice = null
    );

    public record ProductDto(
        Guid Id,
        string Name,
        string Url,
        string? AffiliateUrl,
        string? ImageUrl,
        decimal? CurrentPrice,
        string Currency,
        bool IsBestPrice,
        List<PriceHistoryPointDto> PriceHistory,
        List<CustomFieldDto> CustomFields,
        decimal? LandedPrice = null,
        decimal? ShippingCost = null,
        string? LandedHost = null,
        bool IsBestLandedPrice = false
    );

    public record PriceHistoryPointDto( DateTime Date, decimal Price);

    public class Handler(OphiDbContext dbContext, TimeProvider timeProvider, ILogger<Handler> logger)
    {
        public async Task<Response> Handle(Query request, CancellationToken cancellationToken)
        {
            logger.LogDebug("Fetching comparison group {GroupId} for user {UserId}", request.GroupId, request.UserId);

            var group = await dbContext.ComparisonGroups
                .AsNoTracking()
                .FirstOrDefaultAsync(cg => cg.Id == request.GroupId && cg.UserId == request.UserId, cancellationToken) ??
                throw new NotFoundException("Comparison group not found");

            var days = Math.Clamp(request.Days, 1, 365);
            var now = timeProvider.GetUtcNow().UtcDateTime;

            // Get products in this group with their price history, sorted by price ascending (nulls last)
            var productEntities = await dbContext.Products
                .AsNoTracking()
                .AsSplitQuery()
                .Include(p => p.ProductUrls)
                .Where(p => p.ComparisonGroupId == request.GroupId)
                .OrderBy(p => p.CurrentPrice == null)
                .ThenBy(p => (double?)p.CurrentPrice)
                .ToListAsync(cancellationToken);

            var series = await PriceSeriesLoader.LoadAsync(dbContext, productEntities, now.AddDays(-days), cancellationToken);
            var affiliates = await AffiliateUrlResolver.LoadAsync(dbContext, request.UserId, cancellationToken);
            var rateFor = await ShippingRateLookup.LoadAsync(dbContext, request.UserId, cancellationToken);

            var products = productEntities.Select(p =>
            {
                var firstUrl = p.GetPrimaryUrl();
                var url = firstUrl?.Url ?? "";
                var affiliateUrl = affiliates.Resolve(url, firstUrl?.StoreId);
                var landed = LandedPrice.ForProduct(p, rateFor);

                return new
                {
                    Landed = landed,
                    p.Id,
                    p.Name,
                    Url = url,
                    AffiliateUrl = affiliateUrl,
                    p.ImageUrl,
                    p.CurrentPrice,
                    p.Currency,
                PriceHistory = ChangesOnly(PriceSeries.Daily(series[p.Id], p.Currency, now, days)),
                CustomFields = p.CustomFields
                    .Select(cf => new CustomFieldDto(cf.Name, cf.Value))
                    .ToList()
                };
            }).ToList();

            // Best price: choose the currency first, then the MIN inside it. EUR 80 is not
            // cheaper than USD 100, and rates are display-only (docs/agent-notes.md § Pricing).
            var bestProduct = ProductPriceAggregator.CheapestInDominantCurrency(products, p => p.CurrentPrice, p => p.Currency, p => p.Id);
            var bestPriceProductId = bestProduct?.Id;
            var bestPrice = bestProduct?.CurrentPrice;
            // The same rule over landed prices; a member whose landed price is unknown cannot win.
            var bestLanded = ProductPriceAggregator.CheapestInDominantCurrency(products, p => p.Landed?.Price, p => p.Currency, p => p.Id);

            // Map to DTOs with IsBestPrice flag
            var productDtos = products.Select(p => new ProductDto(
                p.Id,
                p.Name,
                p.Url,
                p.AffiliateUrl,
                p.ImageUrl,
                p.CurrentPrice,
                p.Currency,
                p.Id == bestPriceProductId,
                p.PriceHistory,
                p.CustomFields,
                p.Landed?.Price,
                p.Landed?.Shipping,
                p.Landed?.Host,
                p.Id == bestLanded?.Id
            )).ToList();

            logger.LogDebug("Returning comparison group {GroupId} with {ProductCount} products", group.Id, productDtos.Count);

            return new Response(
                group.Id,
                group.Name,
                group.Description,
                productDtos,
                bestPriceProductId,
                bestPrice,
                group.UpdatedAt,
                bestLanded?.Id,
                bestLanded?.Landed?.Price
            );
        }

        /// <summary>The first day, each day the price changed, and the last: all a stepped line needs.</summary>
        private static List<PriceHistoryPointDto> ChangesOnly(List<(DateOnly Day, decimal Price)> daily) =>
            daily
                .Where((d, i) => i == 0 || i == daily.Count - 1 || d.Price != daily[i - 1].Price)
                .Select(d => new PriceHistoryPointDto(d.Day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), d.Price))
                .ToList();
    }

    public static void MapGetComparisonGroupEndpoint(this IEndpointRouteBuilder routes) =>
        routes.MapGet("/api/v1/comparisons/{id:guid}", async (Guid id, int? days, IMessageBus bus, HttpContext context) =>
        {
            var query = new Query(id, context.User.GetUserId(), days ?? 30);
            var result = await bus.InvokeAsync<Response>(query, context.RequestAborted);
            return Results.Ok(result);
        })
        .WithName("GetComparisonGroup")
        .WithTags("Comparisons")
        .WithSummary("Get a comparison group")
        .WithDescription("Returns a comparison group with all member products, their current prices, price history, and the overall best price. Products are sorted by current price ascending. Each product also carries landedPrice, shippingCost and landedHost (its cheapest price + the user's shipping rate for that site; null when the rate is in another currency, never converted), and bestLandedProductId/bestLandedPrice pick the cheapest landed price by the same rule as the best price.")
        .Produces<Response>(200)
        .RequireAuthorization();
}
