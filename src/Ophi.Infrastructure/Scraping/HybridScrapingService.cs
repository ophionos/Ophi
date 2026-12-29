using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Ophi.Infrastructure.Scraping.Adapters;
using Ophi.Domain.Enums;

namespace Ophi.Infrastructure.Scraping;

/// <summary>
/// A scraping service that tries HTTP-based scraping first, then falls back to Playwright
/// for JavaScript-heavy sites or when HTTP scraping fails.
/// </summary>
public class HybridScrapingService : IScrapingService
{
    private readonly IScrapingService _httpService;
    private readonly IScrapingService _playwrightService;
    private readonly IStoreConfigProvider _configProvider;
    private readonly ILogger<HybridScrapingService> _logger;

    /// <summary>
    /// Constructor for dependency injection using keyed services.
    /// </summary>
    public HybridScrapingService(
        [FromKeyedServices("http")] IScrapingService httpService,
        [FromKeyedServices("playwright")] IScrapingService playwrightService,
        IStoreConfigProvider configProvider,
        ILogger<HybridScrapingService> logger)
    {
        _httpService = httpService;
        _playwrightService = playwrightService;
        _configProvider = configProvider;
        _logger = logger;
    }

    /// <summary>
    /// The longest one page may take, both attempts together. Shorter than the worker's message timeout, so a
    /// page that never finishes is recorded as a failure of that page. The message timeout is a cancellation:
    /// it records nothing and starts the scrape again.
    /// </summary>
    internal TimeSpan Deadline { get; init; } = TimeSpan.FromMinutes(4);

    private async Task<ScrapingResult> WithDeadlineAsync(
        string url, Func<CancellationToken, Task<ScrapingResult>> scrape, CancellationToken cancellationToken)
    {
        using var limited = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limited.CancelAfter(Deadline);
        try
        {
            return await scrape(limited.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Gave up on {Url} after {Deadline}", url, Deadline);
            return ScrapingResult.Failure("The page took too long to load", ScrapeErrorCategory.NetworkError);
        }
    }

    public Task<ScrapingResult> ScrapeWithConfigAsync(string url, StoreConfig config, CancellationToken cancellationToken = default) =>
        WithDeadlineAsync(url, ct => ScrapeWithConfigCoreAsync(url, config, ct), cancellationToken);

    private async Task<ScrapingResult> ScrapeWithConfigCoreAsync(string url, StoreConfig config, CancellationToken cancellationToken)
    {
        ScrapingResult result;

        if (config.RequiresJavaScript)
        {
            _logger.LogDebug("Config {StoreId} requires JavaScript, using Playwright for {Url}", config.Id, url);
            result = await _playwrightService.ScrapeWithConfigAsync(url, config, cancellationToken);
        }
        else
        {
            // Try HTTP first
            _logger.LogDebug("Trying HTTP scraping with config {StoreId} for {Url}", config.Id, url);
            result = await _httpService.ScrapeWithConfigAsync(url, config, cancellationToken);

            // If HTTP scraping failed, try Playwright as fallback
            // Don't fall back if OOS was detected — the HTTP scrape worked correctly
            if (MayRetryInBrowser(result) &&
                (!result.Success || (!result.IsOutOfStock && (result.Name == "Unknown Product" || result.Price == null))))
            {
                _logger.LogDebug("HTTP scraping incomplete for {Url}, falling back to Playwright", url);
                var playwrightResult = await _playwrightService.ScrapeWithConfigAsync(url, config, cancellationToken);

                if (playwrightResult.Success &&
                    (playwrightResult.Name != "Unknown Product" || playwrightResult.Price != null || playwrightResult.IsOutOfStock))
                {
                    result = playwrightResult;
                }
                else if (IsHiddenChallenge(result, playwrightResult))
                {
                    result = playwrightResult;
                }
            }
        }

        return ApplyCurrencyOverride(result, config);
    }

    public Task<ScrapingResult> ScrapeProductAsync(string url, string? selector = null, Guid? userId = null, bool captureHtml = false, CancellationToken cancellationToken = default) =>
        WithDeadlineAsync(url, ct => ScrapeProductCoreAsync(url, selector, userId, captureHtml, ct), cancellationToken);

    private async Task<ScrapingResult> ScrapeProductCoreAsync(string url, string? selector, Guid? userId, bool captureHtml, CancellationToken cancellationToken)
    {
        // Resolve store config — use user-specific configs when userId is available
        var storeConfig = userId.HasValue
            ? await _configProvider.GetConfigForUrlAsync(url, userId.Value, cancellationToken)
            : _configProvider.GetConfigForUrl(url);

        var storeId = storeConfig?.Id ?? "generic";

        // Single source of truth: per-store config decides JS requirement
        var requiresJs = storeConfig?.RequiresJavaScript ?? false;

        ScrapingResult result;

        if (requiresJs)
        {
            _logger.LogDebug("Store {StoreId} requires JavaScript, using Playwright for {Url}", storeId, url);
            result = await _playwrightService.ScrapeProductAsync(url, selector, userId, captureHtml, cancellationToken);
        }
        else
        {
            // Try HTTP first
            _logger.LogDebug("Trying HTTP scraping for {Url}", url);
            result = await _httpService.ScrapeProductAsync(url, selector, userId, captureHtml, cancellationToken);

            // If HTTP scraping failed to get useful data, try Playwright as fallback
            // Don't fall back if OOS was detected — the HTTP scrape worked correctly
            if (MayRetryInBrowser(result) &&
                (!result.Success || (!result.IsOutOfStock && (result.Name == "Unknown Product" || result.Price == null))))
            {
                _logger.LogDebug("HTTP scraping incomplete for {Url}, falling back to Playwright", url);
                var playwrightResult = await _playwrightService.ScrapeProductAsync(url, selector, userId, captureHtml, cancellationToken);

                // Use Playwright result if it's better
                if (playwrightResult.Success &&
                    (playwrightResult.Name != "Unknown Product" || playwrightResult.Price != null || playwrightResult.IsOutOfStock))
                {
                    result = playwrightResult;
                }
                else if (IsHiddenChallenge(result, playwrightResult))
                {
                    result = playwrightResult;
                }
            }
        }

        return ApplyCurrencyOverride(result, storeConfig);
    }

    // Never after a blocked destination: the browser path has the weaker SSRF guard. A store that limits the
    // rate must not be asked again at once, and a browser start is too expensive for a page it cannot load.
    private static bool MayRetryInBrowser(ScrapingResult http) =>
        http.ErrorCategory is not (ScrapeErrorCategory.BlockedDestination or ScrapeErrorCategory.RateLimited)
        && !http.BrowserCannotHelp;

    // Both failed: the browser saw a challenge, which must reach the anti-bot pause and "Solve challenge".
    private static bool IsHiddenChallenge(ScrapingResult http, ScrapingResult browser) =>
        !http.Success && browser.ErrorCategory == ScrapeErrorCategory.AntiBot;

    private static ScrapingResult ApplyCurrencyOverride(ScrapingResult result, StoreConfig? config) =>
        config?.CurrencyOverride is { } currencyOverride ? result with { Currency = currencyOverride } : result;
}
