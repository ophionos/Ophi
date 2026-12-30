using Microsoft.EntityFrameworkCore;
using Ophi.Api.Common.Extensions;
using Ophi.Infrastructure.Persistence;
using Wolverine;

namespace Ophi.Api.Features.Scraping;

public static class GetScrapeHealth
{
    public static void MapGetScrapeHealthEndpoint(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/v1/scrape-health", async (IMessageBus bus, HttpContext context) =>
        {
            var query = new Query { UserId = context.User.GetUserId() };
            var result = await bus.InvokeAsync<Response>(query, context.RequestAborted);
            return Results.Ok(result);
        })
        .WithName("GetScrapeHealth")
        .WithTags("Scraping")
        .WithSummary("Get per-domain scrape health stats")
        .WithDescription("Returns aggregate scrape health statistics per store domain for the last 7 days. Includes success rate, duration percentiles, and anomaly counts.")
        .Produces<Response>(200)
        .RequireAuthorization();
    }

    public record Query
    {
        public Guid UserId { get; init; }
    }

    public record Response(List<DomainHealth> Domains, ScrapeHealthSummary Summary);

    public record DomainHealth(
        string Domain,
        int TotalScrapes,
        int SuccessCount,
        int FailureCount,
        double SuccessRate,
        int ScrapesToday,
        double P50DurationMs,
        double P95DurationMs,
        string? LastFailureMessage,
        DateTime? LastFailureAt,
        DateTime? LastScrapeAt
    );

    public record ScrapeHealthSummary(
        int TotalDomains,
        int TotalScrapes7d,
        // Null when no scrapes fall in the window — there is no rate to report. Distinct from 0.0,
        // which is a real "everything failed". Clients must render null as "no data", not as 100%.
        double? OverallSuccessRate,
        int DomainsHealthy,
        int DomainsDegraded,
        int DomainsUnhealthy
    );

    public class Handler(OphiDbContext dbContext, TimeProvider timeProvider, ILogger<Handler> logger)
    {
        public async Task<Response> Handle(Query query, CancellationToken cancellationToken)
        {
            logger.LogDebug("Fetching scrape health for user {UserId}", query.UserId);

            var now = timeProvider.GetUtcNow().UtcDateTime;
            var cutoff = now.AddDays(-7);
            var todayCutoff = now.Date;

            var userLogs = dbContext.ScrapeLogs
                .AsNoTracking()
                .Where(s => s.CreatedAt >= cutoff &&
                    dbContext.Products.Any(p => p.Id == s.ProductId && p.UserId == query.UserId));

            // Grouped in SQL: a week of one busy account is hundreds of thousands of rows.
            var buckets = await userLogs
                .GroupBy(s => new { s.StoreDomain, s.Success, Bucket = s.DurationMs / DurationBucketMs })
                .Select(g => new
                {
                    g.Key.StoreDomain,
                    g.Key.Success,
                    Count = g.Count(),
                    Today = g.Count(s => s.CreatedAt >= todayCutoff),
                    AverageMs = g.Average(s => (double)s.DurationMs),
                    LastAt = g.Max(s => s.CreatedAt)
                })
                .ToListAsync(cancellationToken);

            var lastFailures = await userLogs
                .Where(s => !s.Success)
                .GroupBy(s => s.StoreDomain)
                .Select(g => g.OrderByDescending(s => s.CreatedAt)
                    .Select(s => new { s.StoreDomain, s.Error, s.CreatedAt })
                    .First())
                .ToListAsync(cancellationToken);

            var domains = buckets
                .GroupBy(b => DomainName(b.StoreDomain))
                .Select(g =>
                {
                    var total = g.Sum(b => b.Count);
                    var successCount = g.Where(b => b.Success).Sum(b => b.Count);
                    var durations = g.Where(b => b.Success).Select(b => (b.AverageMs, b.Count))
                        .OrderBy(b => b.AverageMs).ToList();
                    var lastFailure = lastFailures.Where(f => DomainName(f.StoreDomain) == g.Key)
                        .MaxBy(f => f.CreatedAt);

                    return new DomainHealth(
                        Domain: g.Key,
                        TotalScrapes: total,
                        SuccessCount: successCount,
                        FailureCount: total - successCount,
                        SuccessRate: Math.Round((double)successCount / total, 4),
                        ScrapesToday: g.Sum(b => b.Today),
                        P50DurationMs: Math.Round(Percentile(durations, 0.50), 1),
                        P95DurationMs: Math.Round(Percentile(durations, 0.95), 1),
                        LastFailureMessage: lastFailure?.Error,
                        LastFailureAt: lastFailure?.CreatedAt,
                        LastScrapeAt: g.Max(b => b.LastAt)
                    );
                })
                .OrderByDescending(d => d.TotalScrapes)
                .ToList();

            var totalScrapes = domains.Sum(d => d.TotalScrapes);
            var totalSuccess = domains.Sum(d => d.SuccessCount);
            double? overallRate = totalScrapes > 0 ? (double)totalSuccess / totalScrapes : null;

            var summary = new ScrapeHealthSummary(
                TotalDomains: domains.Count,
                TotalScrapes7d: totalScrapes,
                OverallSuccessRate: overallRate is null ? null : Math.Round(overallRate.Value, 4),
                DomainsHealthy: domains.Count(d => d.SuccessRate >= 0.95),
                DomainsDegraded: domains.Count(d => d.SuccessRate >= 0.80 && d.SuccessRate < 0.95),
                DomainsUnhealthy: domains.Count(d => d.SuccessRate < 0.80)
            );

            logger.LogDebug("Returning scrape health: {DomainCount} domains, {TotalScrapes} scrapes for user {UserId}",
                domains.Count, totalScrapes, query.UserId);

            return new Response(domains, summary);
        }

        /// <summary>Percentiles are read from buckets of this width, so they are off by less than it.</summary>
        private const int DurationBucketMs = 10;

        private static string DomainName(string? stored) => string.IsNullOrEmpty(stored) ? "unknown" : stored;

        /// <summary>Interpolated percentile; each bucket stands for <c>Count</c> scrapes of its average duration.</summary>
        private static double Percentile(List<(double AverageMs, int Count)> sorted, double percentile)
        {
            var count = sorted.Sum(b => b.Count);
            if (count == 0) return 0;

            double ValueAt(int index)
            {
                foreach (var bucket in sorted)
                {
                    if (index < bucket.Count) return bucket.AverageMs;
                    index -= bucket.Count;
                }
                return sorted[^1].AverageMs;
            }

            var position = percentile * (count - 1);
            var lower = (int)Math.Floor(position);
            var weight = position - lower;

            return ValueAt(lower) * (1 - weight) + ValueAt((int)Math.Ceiling(position)) * weight;
        }
    }
}
