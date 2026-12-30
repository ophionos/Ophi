using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Ophi.Domain.Entities;
using Ophi.Domain.Enums;
using Ophi.Domain.Messages.Commands;
using Ophi.Domain.Messages.Events;
using Ophi.Domain.Services;
using Ophi.Infrastructure.Persistence;
using Ophi.Infrastructure.Persistence.Configurations;
using Ophi.Infrastructure.Metrics;
using Ophi.Infrastructure.Scraping;
using Ophi.Infrastructure.Scraping.Adapters;
using Ophi.Worker.Settings;
using Wolverine;
using Wolverine.Attributes;

namespace Ophi.Worker.Handlers;

[WolverineHandler]
public static class ScrapeNewProductHandler
{
    /// <summary>
    /// How long an initial-scrape claim blocks other deliveries. It must outlast the slowest scrape
    /// (page-fetch delay, HTTP, then Playwright's 60 s + 15 s + 20 s + 15 s waits); after it, the
    /// dispatcher's reconciliation can re-run a scrape whose worker died mid-flight.
    /// </summary>
    internal static readonly TimeSpan InitialScrapeLease = TimeSpan.FromMinutes(10);

    public static async Task<PriceUpdatedEvent?> HandleAsync(
        ScrapeProductUrlCommand command,
        OphiDbContext dbContext,
        IScrapingService scrapingService,
        IAutoCreateStoreService autoCreateStoreService,
        IStoreConfigProvider configProvider,
        IOptions<WorkerSettings> workerSettings,
        TimeProvider timeProvider,
        IMessageBus bus,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        logger.LogInformation("Starting scrape for product URL {ProductUrlId}", command.ProductUrlId);
        var now = timeProvider.GetUtcNow().UtcDateTime;

        var productUrl = await dbContext.ProductUrls
            .Include(pu => pu.Product)
                .ThenInclude(p => p.User)
            .FirstOrDefaultAsync(pu => pu.Id == command.ProductUrlId, cancellationToken);

        if (productUrl == null)
        {
            logger.LogWarning("ProductUrl {ProductUrlId} not found", command.ProductUrlId);
            return null;
        }

        var product = productUrl.Product;

        if (!command.Force && product.Status != ProductStatus.Pending)
        {
            logger.LogDebug("Product {ProductId} is not pending (status: {Status}), skipping",
                product.Id, product.Status);
            return null;
        }

        // The Pending check alone is not enough: Status leaves Pending only when the scrape commits,
        // so the API publish and a dispatcher reconciliation tick can both pass it while the first
        // scrape is in flight. The conditional UPDATE is atomic, so exactly one delivery wins. A forced
        // retry skips the claim — the user asked for a new scrape.
        if (!command.Force)
        {
            var leaseCutoff = now - InitialScrapeLease;
            var claimed = await dbContext.ProductUrls
                .Where(pu => pu.Id == productUrl.Id
                    && (pu.InitialScrapeClaimedAt == null || pu.InitialScrapeClaimedAt < leaseCutoff))
                .ExecuteUpdateAsync(s => s.SetProperty(pu => pu.InitialScrapeClaimedAt, now), cancellationToken);

            if (claimed == 0)
            {
                logger.LogDebug("Initial scrape of product URL {ProductUrlId} is already in flight, skipping",
                    productUrl.Id);
                return null;
            }
        }

        var storeDomain = AppMetrics.ExtractStore(productUrl.Url);

        // Ping the user's open streams to refetch once a scrape outcome (success / OOS / failure) is
        // committed. Thin signal; short expiry so a durable-queue replay after a restart is dropped.
        // Not called on early no-op returns or the catch's rethrow (that path retries).
        Task PublishScrapeCompleted() => bus.PublishAsync(
            new LiveUpdate(product.UserId, LiveUpdate.ScrapeCompleted, product.Id),
            new DeliveryOptions { DeliverWithin = TimeSpan.FromSeconds(30) }).AsTask();

        try
        {
            await PageFetchDelayHelper.ApplyAsync(product.User, cancellationToken);

            var stopwatch = Stopwatch.StartNew();
            // captureHtml: true — this is the first-time scrape, so ask the generic path for the
            // rendered HTML to drive auto store-config creation (incl. the Playwright fallback, which
            // otherwise returns null HTML). Recurring scrapes in CheckProductPriceHandler leave it false.
            var result = await scrapingService.ScrapeProductAsync(
                productUrl.Url,
                productUrl.Selector,
                product.UserId,
                captureHtml: true,
                cancellationToken: cancellationToken);
            stopwatch.Stop();

            await using var productLock = await ScrapeOutcomeWriter.LockProductAsync(dbContext, product.Id, cancellationToken);

            // A scrape takes up to minutes; apply its result to the rows as they are now.
            if (!await ScrapeOutcomeWriter.ReloadAsync(dbContext, productUrl, product, cancellationToken))
            {
                logger.LogInformation("Product URL {ProductUrlId} was removed during its scrape", command.ProductUrlId);
                return null;
            }

            // Success with price and not out of stock
            if (result is { Success: true, Price: not null } && !result.IsOutOfStock)
            {
                ApplyDetails(product, result);
                product.MarkActive();

                var labelCorrected = await ScrapeOutcomeWriter.CorrectCurrencyLabelAsync(
                    dbContext, productUrl, product, result.Price.Value, result.Currency, cancellationToken);
                productUrl.RecordSuccessfulScrape(result.Price.Value, result.Currency, now);
                productUrl.Selector = result.DetectedSelector ?? productUrl.Selector;

                // Recompute across all live URLs instead of assigning this URL's price to the
                // product. On the initial Pending scrape this URL is the only contributor, so the
                // outcome is unchanged (and ApplyAggregate's re-anchor rule adopts a foreign scrape
                // currency over the product's "USD" default). But this handler also runs with
                // Force:true from the manual retry action on an existing multi-URL product, where a
                // direct assignment discarded the MIN across siblings and re-denominated the product
                // from whichever URL happened to be retried.
                var oldProductPrice = product.CurrentPrice;
                // Captured before ApplyAggregate, which may re-anchor the product's currency.
                var oldProductCurrency = product.Currency;

                var otherUrlData = await dbContext.ProductUrls
                    .Where(pu => pu.ProductId == product.Id
                        && pu.Id != productUrl.Id
                        && pu.Status != ProductUrlStatus.Paused
                        && pu.CurrentPrice != null)
                    .Select(pu => new { Price = pu.CurrentPrice!.Value, pu.Currency })
                    .ToListAsync(cancellationToken);

                var allUrlPrices = otherUrlData
                    .Select(u => new ProductPriceAggregator.UrlPrice(u.Price, u.Currency))
                    .Append(new ProductPriceAggregator.UrlPrice(result.Price.Value, productUrl.Currency))
                    .ToList();

                ProductPriceAggregator.ApplyAggregate(product, allUrlPrices);

                dbContext.ScrapeLogs.Add(ScrapeOutcomeWriter.BuildSuccessLog(
                    product.Id, productUrl.Id, result.Price.Value,
                    stopwatch.ElapsedMilliseconds, storeDomain));

                await ScrapeOutcomeWriter.SaveAsync(dbContext, productLock, cancellationToken);
                if (labelCorrected)
                    await ScrapeOutcomeWriter.CorrectBasketAlertsAsync(dbContext, productUrl, cancellationToken);

                logger.LogInformation("Successfully scraped product URL {ProductUrlId}: {Name} - {Price} {Currency}",
                    command.ProductUrlId, product.Name, result.Price, result.Currency);

                await TryAutoCreateStoreAsync(
                    productUrl.Url, result, product.UserId,
                    dbContext, autoCreateStoreService, configProvider, logger, cancellationToken);

                await PublishScrapeCompleted();

                // Product tier carries the MIN-across-URLs aggregate (alerts, price-changed webhook);
                // URL tier carries what this scrape actually saw (per-URL history). On the initial
                // scrape oldProductPrice is null and the two tiers coincide, as before.
                return new PriceUpdatedEvent(
                    product.Id,
                    oldProductPrice,
                    product.CurrentPrice!.Value,
                    product.Currency,
                    productUrl.Id,
                    result.Price.Value,
                    productUrl.Currency,
                    oldProductCurrency);
            }

            // Out of stock on initial scrape — product exists but is unavailable
            if (result.IsOutOfStock)
            {
                ApplyDetails(product, result);
                // The forced retry reaches already-priced products; a kept price keeps its currency.
                product.AdoptCurrencyWhileUnpriced(result.Currency);
                if (product.CurrentPrice is null)
                {
                    foreach (var alert in await dbContext.Alerts
                                 .Where(a => a.ProductId == product.Id && a.CurrencyIsAssumed).ToListAsync(cancellationToken))
                        alert.AdoptCurrency(product.Currency, priced: false);
                }
                product.MarkActive(); // Product exists, just OOS

                productUrl.MarkOutOfStock(now, result.Currency);
                productUrl.Selector = result.DetectedSelector ?? productUrl.Selector;

                dbContext.ScrapeLogs.Add(ScrapeOutcomeWriter.BuildSuccessLog(
                    product.Id, productUrl.Id, result.Price,
                    stopwatch.ElapsedMilliseconds, storeDomain, isOutOfStock: true));

                dbContext.Notifications.Add(new Notification
                {
                    Id = Guid.NewGuid(),
                    UserId = product.UserId,
                    ProductId = product.Id,
                    Title = Notification.BuildTitle("Out of stock", product.Name),
                    Message = "Product was found but appears to be out of stock.",
                    Type = NotificationType.OutOfStock
                });

                await ScrapeOutcomeWriter.SaveAsync(dbContext, productLock, cancellationToken);

                logger.LogInformation("Product URL {ProductUrlId} scraped but out of stock: {Name}",
                    command.ProductUrlId, product.Name);

                await TryAutoCreateStoreAsync(
                    productUrl.Url, result, product.UserId,
                    dbContext, autoCreateStoreService, configProvider, logger, cancellationToken);

                await PublishScrapeCompleted();
                return null;
            }

            // Failure
            await MarkErrorIfNoOtherUrlWorksAsync(dbContext, product, productUrl, workerSettings.Value, cancellationToken);
            productUrl.RecordFailure(result.Error ?? "Failed to extract price", now, result.ErrorCategory);

            dbContext.ScrapeLogs.Add(ScrapeOutcomeWriter.BuildFailureLog(
                product.Id, productUrl.Id, result.Error ?? "Failed to extract price",
                stopwatch.ElapsedMilliseconds, storeDomain));

            await ScrapeOutcomeWriter.SaveAsync(dbContext, productLock, cancellationToken);

            logger.LogWarning("Failed to scrape product URL {ProductUrlId}: {Error}",
                command.ProductUrlId, result.Error);

            await PublishScrapeCompleted();
            return null;
        }
        // The database went away, not the store. Recorded as a failed scrape it would set the product to Error,
        // which nothing checks again. Give the claim back so the retry, or the dispatcher's poll, scrapes it.
        catch (Exception ex) when (DatabaseOutage.Is(ex))
        {
            logger.LogWarning(ex, "The database was unavailable after scraping product URL {ProductUrlId}", command.ProductUrlId);
            dbContext.ChangeTracker.Clear();
            try
            {
                // The context can still hold the transaction and connection that broke.
                await dbContext.Database.UseTransactionAsync(null, cancellationToken);
                await dbContext.Database.CloseConnectionAsync();
                await dbContext.ProductUrls.Where(pu => pu.Id == command.ProductUrlId)
                    .ExecuteUpdateAsync(s => s.SetProperty(pu => pu.InitialScrapeClaimedAt, (DateTime?)null), cancellationToken);
            }
            catch (Exception stillDown) when (DatabaseOutage.Is(stillDown))
            {
                // The claim runs out by itself (InitialScrapeLease).
            }
            throw;
        }
        // Cancellation escapes untouched: it is not a scrape failure (docs/agent-notes.md § Messaging).
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Error scraping product URL {ProductUrlId}", command.ProductUrlId);

            // A failed save leaves its changes tracked, and saving them again would fail the same way.
            dbContext.ChangeTracker.Clear();
            var failedUrl = await dbContext.ProductUrls
                .Include(pu => pu.Product)
                    .ThenInclude(p => p.User)
                .FirstOrDefaultAsync(pu => pu.Id == command.ProductUrlId, cancellationToken);
            if (failedUrl != null)
            {
                await MarkErrorIfNoOtherUrlWorksAsync(dbContext, failedUrl.Product, failedUrl, workerSettings.Value, cancellationToken);
                failedUrl.RecordFailure(ex.Message, now);
                await dbContext.SaveChangesAsync(cancellationToken);
            }

            throw;
        }
    }

    /// <summary>
    /// The first scrape names the product. A forced retry also runs on products the user has renamed,
    /// so there the name stays, and a page without an image does not remove the one we have.
    /// </summary>
    private static void ApplyDetails(Product product, ScrapingResult result)
    {
        if (product.Status == ProductStatus.Pending || product.NeedsName)
            product.Name = result.Name ?? product.Name;
        product.ImageUrl = result.ImageUrl ?? product.ImageUrl;
    }

    /// <summary>
    /// Error stops the whole product: the dispatcher checks only Active ones. So one failed URL sets it only
    /// when no other URL can still deliver a price. While the product is Pending that is a URL not scraped
    /// yet; later, one below the failure threshold (as in <see cref="CheckProductPriceHandler"/>).
    /// </summary>
    private static async Task MarkErrorIfNoOtherUrlWorksAsync(
        OphiDbContext dbContext, Product product, ProductUrl failedUrl, WorkerSettings settings, CancellationToken cancellationToken)
    {
        var others = dbContext.ProductUrls.Where(pu =>
            pu.ProductId == product.Id && pu.Id != failedUrl.Id && pu.Status != ProductUrlStatus.Paused);
        var maxFailures = product.User.AutoPauseAfterFailures ?? settings.MaxFailuresBeforeError;

        var anotherWorks = product.Status == ProductStatus.Pending
            ? await others.AnyAsync(pu => pu.LastCheckedAt == null, cancellationToken)
            : await others.AnyAsync(pu => pu.FailureCount < maxFailures, cancellationToken);

        if (!anotherWorks)
            product.MarkAsError();
    }

    /// <summary>
    /// Creates a store config for a site the generic adapter handled. Runs after the scrape result is
    /// committed and saves on its own, so nothing that goes wrong here can cost the product.
    /// </summary>
    private static async Task TryAutoCreateStoreAsync(
        string url,
        ScrapingResult result,
        Guid userId,
        OphiDbContext dbContext,
        IAutoCreateStoreService autoCreateStoreService,
        IStoreConfigProvider configProvider,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (result.StoreId is not (null or "generic") || result.FetchedHtml is null)
            return;

        StoreConfiguration? entity = null;
        try
        {
            var analysisResult = await autoCreateStoreService.AnalyzeHtmlAsync(result.FetchedHtml, url, cancellationToken);
            if (analysisResult == null)
            {
                logger.LogDebug("Auto-store analysis found no viable selectors for {Url}", url);
                return;
            }

            // Check if user already has a store config for this domain
            var existingConfig = await configProvider.GetConfigForUrlAsync(url, userId, cancellationToken);
            if (existingConfig != null && !existingConfig.IsBuiltIn)
            {
                logger.LogDebug("User already has store config for domain {Domain}", analysisResult.Domain);
                return;
            }

            var storeId = $"auto-{analysisResult.Domain.Replace('.', '-')}";
            if (storeId.Length > StoreConfigurationConfiguration.StoreIdMaxLength)
            {
                logger.LogDebug("Domain {Domain} is too long for an auto-created store ID", analysisResult.Domain);
                return;
            }

            // Skip if a store with this auto-generated ID already exists (e.g. from a prior auto-creation)
            var alreadyExists = await dbContext.StoreConfigurations
                .AnyAsync(s => s.UserId == userId && s.StoreId == storeId, cancellationToken);
            if (alreadyExists)
            {
                logger.LogDebug("Auto-store '{StoreId}' already exists, skipping creation", storeId);
                return;
            }

            entity = new StoreConfiguration
            {
                StoreId = storeId,
                Name = analysisResult.StoreName,
                DomainPatternsJson = JsonSerializer.Serialize(new[] { analysisResult.Domain }),
                SelectorsJson = JsonSerializer.Serialize(analysisResult.Selectors),
                UserId = userId,
                IsAutoCreated = true
            };

            dbContext.StoreConfigurations.Add(entity);
            await dbContext.SaveChangesAsync(cancellationToken);
            configProvider.InvalidateCache(userId);

            logger.LogInformation("Auto-created store config '{StoreId}' for domain {Domain}",
                storeId, analysisResult.Domain);
        }
        catch (Exception ex)
        {
            // Two URLs of one new site can get here together; the second insert loses.
            if (entity != null)
                dbContext.Entry(entity).State = EntityState.Detached;
            logger.LogWarning(ex, "Failed to auto-create store config for {Url}", url);
        }
    }
}
