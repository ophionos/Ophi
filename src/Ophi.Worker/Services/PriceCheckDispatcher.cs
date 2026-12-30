using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Ophi.Domain.Entities;
using Ophi.Domain.Enums;
using Ophi.Domain.Messages.Commands;
using Ophi.Infrastructure.Persistence;
using Ophi.Worker.Handlers;
using Ophi.Worker.Settings;
using Wolverine;


namespace Ophi.Worker.Services;

public class PriceCheckDispatcher(
    IServiceProvider serviceProvider,
    DataRetentionService dataRetentionService,
    ExchangeRateRefresher exchangeRateRefresher,
    IOptions<WorkerSettings> workerSettings,
    TimeProvider timeProvider,
    ILogger<PriceCheckDispatcher> logger) : BackgroundService
{
    private readonly WorkerSettings _settings = workerSettings.Value;

    private static readonly string HeartbeatPath =
        Environment.GetEnvironmentVariable("WORKER_HEARTBEAT_PATH")
            ?? Path.Combine(Path.GetTempPath(), "ophi-worker.heartbeat");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Price check dispatcher started (Interval: {Interval}s, BatchSize: {BatchSize})",
            _settings.DispatchIntervalSeconds, _settings.BatchSize);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await dataRetentionService.CleanupIfDueAsync(stoppingToken);
                await exchangeRateRefresher.RefreshIfDueAsync(stoppingToken);
                await DispatchPendingProductsAsync(stoppingToken);
                await DispatchDueProductUrlsAsync(stoppingToken);
                await StampHeartbeatAsync(stoppingToken);
                // Last, so a worker that cannot reach its database turns unhealthy.
                WriteHeartbeat();
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error in price check dispatcher");
            }

            await Task.Delay(TimeSpan.FromSeconds(_settings.DispatchIntervalSeconds), stoppingToken);
        }

        logger.LogInformation("Price check dispatcher stopped");
    }

    private async Task StampHeartbeatAsync(CancellationToken cancellationToken)
    {
        using var scope = serviceProvider.CreateScope();
        await StampHeartbeatAsync(scope.ServiceProvider.GetRequiredService<OphiDbContext>(), timeProvider.GetUtcNow().UtcDateTime,
            TimeSpan.FromSeconds(_settings.DispatchIntervalSeconds), cancellationToken);
    }

    /// <summary>Unlike the file, which only the container's health check sees, this row reaches the users.</summary>
    internal static async Task StampHeartbeatAsync(OphiDbContext dbContext, DateTime now, TimeSpan interval, CancellationToken cancellationToken)
    {
        var staleAfter = WorkerHeartbeat.StaleAfterFor(now, interval);
        var updated = await dbContext.WorkerHeartbeats.ExecuteUpdateAsync(
            s => s.SetProperty(h => h.LastSeenAt, now).SetProperty(h => h.StaleAfter, staleAfter), cancellationToken);
        if (updated > 0) return;

        dbContext.WorkerHeartbeats.Add(new WorkerHeartbeat { LastSeenAt = now, StaleAfter = staleAfter });
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private void WriteHeartbeat()
    {
        try
        {
            File.WriteAllText(HeartbeatPath, timeProvider.GetUtcNow().UtcDateTime.ToString("O"));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to write heartbeat file at {Path}", HeartbeatPath);
        }
    }

    // Reconciliation backstop. Since Phase 2, the instant trigger for a new product's first scrape is
    // the API's PublishAsync(ScrapeProductUrlCommand) — delivered durably over the Postgres transport
    // (split) or handled in-process (embedded). This poll is the defense-in-depth net: it re-publishes
    // for any product still Pending (e.g. a publish lost to a crash between commit and send). A
    // duplicate delivery is a no-op: the handler's Pending guard covers one that arrives after the
    // first scrape committed, and its atomic InitialScrapeClaimedAt claim covers one that arrives while
    // the first scrape is still in flight. The filter below only saves publishes; it is not
    // atomic, so the handler's claim is the real guard. Note: the command it publishes routes to the LOCAL
    // scraping queue in this worker process — only the SplitApi config routes
    // ScrapeProductUrlCommand back out to the Postgres queue, so there is no send-back-out loop here.
    private async Task DispatchPendingProductsAsync(CancellationToken cancellationToken)
    {
        using var scope = serviceProvider.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<OphiDbContext>();
        var messageBus = scope.ServiceProvider.GetRequiredService<IMessageBus>();

        // Dispatch per-ProductUrl for pending products, except those whose first scrape is in flight
        var leaseCutoff = timeProvider.GetUtcNow().UtcDateTime - ScrapeNewProductHandler.InitialScrapeLease;
        var pendingProductUrls = await dbContext.ProductUrls
            .Where(pu => pu.Product.Status == ProductStatus.Pending)
            .Where(pu => pu.InitialScrapeClaimedAt == null || pu.InitialScrapeClaimedAt < leaseCutoff)
            .OrderBy(pu => pu.CreatedAt)
            .Take(_settings.BatchSize)
            .Select(pu => pu.Id)
            .ToListAsync(cancellationToken);

        if (pendingProductUrls.Count == 0)
            return;

        logger.LogInformation("Dispatching initial scrape for {Count} pending product URLs", pendingProductUrls.Count);

        foreach (var productUrlId in pendingProductUrls)
        {
            await messageBus.PublishAsync(new ScrapeProductUrlCommand(productUrlId));
        }
    }

    // Minimum check interval enforced by the settings validator. Anything below this is invalid
    // input, so every due URL has a LastCheckedAt older than this floor (or null).
    private const int MinCheckIntervalMinutes = 15;

    /// <summary>
    /// The due URLs, oldest check first. Every condition belongs in this SQL, before the Take: a URL that is
    /// not due is not re-stamped, so it stays among the oldest, and enough of them (say, a user with weekly
    /// checks) would fill the batch and starve every URL that is due. The validator-floor cutoff is redundant
    /// with the interval but cheaply rules out recent checks before the joins' interval math. LastCheckedAt
    /// is deliberately not indexed, so that stamping it stays a HOT update.
    /// </summary>
    internal static Task<List<Guid>> SelectDueProductUrlIdsAsync(
        IQueryable<ProductUrl> productUrls, DateTime now, int batchSize, CancellationToken cancellationToken)
    {
        var staleCutoff = now.AddMinutes(-MinCheckIntervalMinutes);

        return productUrls
            // A product stopped by an outage is still checked, at the backoff's pace (ProductUrl.FailedTemporarily).
            .Where(pu => pu.Product.Status == ProductStatus.Active ||
                (pu.Product.Status == ProductStatus.Error &&
                 (pu.LastErrorCategory == ScrapeErrorCategory.NetworkError || pu.LastErrorCategory == ScrapeErrorCategory.ServerError)))
            .Where(pu => pu.Status != ProductUrlStatus.Paused)
            .Where(pu => pu.LastCheckedAt == null || pu.LastCheckedAt < staleCutoff)
            .Where(pu => pu.BackoffUntil == null || pu.BackoffUntil <= now)
            .Where(pu => pu.LastCheckedAt == null || pu.LastCheckedAt.Value.AddMinutes(
                pu.Product.CheckIntervalMinutes ?? pu.Product.User.DefaultCheckIntervalMinutes ?? 60) < now)
            .Where(pu => pu.LastCheckedAt == null || pu.Product.User.ScrapeCacheTtlMinutes == null
                || pu.LastCheckedAt.Value.AddMinutes(pu.Product.User.ScrapeCacheTtlMinutes.Value) < now)
            // Never-checked and manually retried URLs (null) first; Postgres alone would sort them last.
            .OrderBy(pu => pu.LastCheckedAt != null)
            .ThenBy(pu => pu.LastCheckedAt)
            .Take(batchSize)
            .Select(pu => pu.Id)
            .ToListAsync(cancellationToken);
    }

    private async Task DispatchDueProductUrlsAsync(CancellationToken cancellationToken)
    {
        using var scope = serviceProvider.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<OphiDbContext>();
        var messageBus = scope.ServiceProvider.GetRequiredService<IMessageBus>();

        var now = timeProvider.GetUtcNow().UtcDateTime;

        var dueProductUrlIds = await SelectDueProductUrlIdsAsync(
            dbContext.ProductUrls, now, _settings.BatchSize, cancellationToken);

        if (dueProductUrlIds.Count == 0)
        {
            logger.LogDebug("No product URLs due for price check");
            return;
        }

        logger.LogInformation("Dispatching price checks for {Count} product URLs", dueProductUrlIds.Count);

        // Stamp LastCheckedAt before dispatching to prevent re-dispatch if the process restarts
        // mid-loop. A crash between stamp and publish means at most one skipped check cycle,
        // which is acceptable. Without this, a crash would re-queue all URLs immediately.
        await dbContext.ProductUrls
            .Where(pu => dueProductUrlIds.Contains(pu.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(pu => pu.LastCheckedAt, now), cancellationToken);

        foreach (var productUrlId in dueProductUrlIds)
        {
            // LastCheckedAt is stamped above, so a URL still waiting in the queue comes due again. Its message
            // expires before that can happen, or checks slower than their interval would pile up for ever.
            await messageBus.PublishAsync(new CheckProductUrlPriceCommand(productUrlId),
                new DeliveryOptions { DeliverWithin = TimeSpan.FromMinutes(MinCheckIntervalMinutes) });
        }

        logger.LogDebug("Dispatched {Count} price check commands", dueProductUrlIds.Count);
    }
}
