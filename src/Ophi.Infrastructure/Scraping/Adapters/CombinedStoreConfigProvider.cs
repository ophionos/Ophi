using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Ophi.Infrastructure.Persistence;

namespace Ophi.Infrastructure.Scraping.Adapters;

/// <summary>
/// Provides store configurations by combining built-in (code) and user-defined (database) configs.
/// User-defined configs take precedence over built-in configs for matching domains.
/// </summary>
public class CombinedStoreConfigProvider(
    OphiDbContext dbContext,
    CodeStoreConfigProvider codeProvider,
    IMemoryCache cache,
    ILogger<CombinedStoreConfigProvider> logger) : IStoreConfigProvider
{
    private static readonly TimeSpan CacheExpiration = TimeSpan.FromMinutes(1);
    private const string CacheKeyPrefix = "store-configs-";

    /// <summary>
    /// Gets all built-in store configurations (synchronous, for backwards compatibility).
    /// For user-specific configs, use GetConfigsForUserAsync.
    /// </summary>
    public IReadOnlyList<StoreConfig> GetAllConfigs() => codeProvider.GetAllConfigs();

    /// <summary>
    /// Gets the built-in store configuration that matches the given URL (synchronous).
    /// For user-specific matching, use GetConfigForUrlAsync.
    /// </summary>
    public StoreConfig? GetConfigForUrl(string url) => codeProvider.GetConfigForUrl(url);

    /// <summary>
    /// Gets the generic/fallback store configuration.
    /// </summary>
    public StoreConfig GetGenericConfig() => codeProvider.GetGenericConfig();

    /// <summary>
    /// Gets all store configurations for a specific user (includes built-in stores).
    /// User-defined configs are listed first.
    /// </summary>
    public async Task<IReadOnlyList<StoreConfig>> GetConfigsForUserAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var userConfigs = await GetUserConfigsFromCacheOrDbAsync(userId, cancellationToken);
        var builtInConfigs = codeProvider.GetAllConfigs();

        // Combine: user configs first, then built-in configs that don't conflict
        var result = new List<StoreConfig>(userConfigs);
        var userStoreIds = new HashSet<string>(userConfigs.Select(c => c.Id), StringComparer.OrdinalIgnoreCase);

        result.AddRange(builtInConfigs.Where(builtIn => !userStoreIds.Contains(builtIn.Id)));

        return result;
    }

    /// <summary>
    /// Gets the store configuration that matches the given URL for a specific user.
    /// User-defined configs take precedence over built-in configs.
    /// </summary>
    public async Task<StoreConfig?> GetConfigForUrlAsync(string url, Guid userId, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var host = NormalizeHost(uri.Host);

        // First, check user-defined configs
        var userConfigs = await GetUserConfigsFromCacheOrDbAsync(userId, cancellationToken);
        var userMatch = FindMatchingConfig(userConfigs.Where(c => !c.IsBuiltIn), host);
        if (userMatch is not null)
        {
            return userMatch;
        }

        // Fall back to built-in configs, with the user's affiliate overlay if there is one
        var builtIn = codeProvider.GetConfigForUrl(url);
        return userConfigs.FirstOrDefault(c => c.IsBuiltIn && c.Id == builtIn?.Id) ?? builtIn;
    }

    /// <summary>
    /// Invalidates the cache for a specific user's store configurations.
    /// </summary>
    public void InvalidateCache(Guid userId)
    {
        var cacheKey = $"{CacheKeyPrefix}{userId}";
        cache.Remove(cacheKey);
    }

    private async Task<IReadOnlyList<StoreConfig>> GetUserConfigsFromCacheOrDbAsync(Guid userId, CancellationToken cancellationToken)
    {
        var cacheKey = $"{CacheKeyPrefix}{userId}";

        if (cache.TryGetValue(cacheKey, out IReadOnlyList<StoreConfig>? cached) && cached != null)
        {
            return cached;
        }

        var dbConfigs = await dbContext.StoreConfigurations
            .Where(s => s.UserId == userId)
            .ToListAsync(cancellationToken);

        var configs = dbConfigs.Select(ToStoreConfig).ToList();

        cache.Set<IReadOnlyList<StoreConfig>>(cacheKey, configs, new MemoryCacheEntryOptions
        {
            // Absolute: InvalidateCache cannot reach the split worker's copy, and reads would keep a sliding entry alive
            AbsoluteExpirationRelativeToNow = CacheExpiration
        });

        return configs;
    }

    private StoreConfig ToStoreConfig(Domain.Entities.StoreConfiguration entity)
    {
        var bad = false;
        var domainPatterns = ReadJson<string[]>(entity.DomainPatternsJson, ref bad);
        var selectors = ReadJson<StoreSelectorConfig>(entity.SelectorsJson, ref bad);
        if (bad)
        {
            // Half a row is no use: domains without selectors would take URLs away from the generic config.
            logger.LogWarning("Store configuration '{StoreId}' holds unreadable JSON; ignoring it", entity.StoreId);
            (domainPatterns, selectors) = (null, null);
        }

        domainPatterns ??= [];
        selectors ??= new StoreSelectorConfig { PriceSelectors = [], NameSelectors = [], ImageSelectors = [] };

        // A row with nothing to scrape by, named after a built-in store, only adds the user's affiliate code to it.
        if (domainPatterns.Length == 0 && selectors.PriceSelectors is not { Length: > 0 }
            && codeProvider.GetAllConfigs().FirstOrDefault(c =>
                string.Equals(c.Id, entity.StoreId, StringComparison.OrdinalIgnoreCase)) is { } builtIn)
        {
            return builtIn with
            {
                EntityId = entity.Id,
                AffiliateParamName = entity.AffiliateParamName,
                AffiliateTag = entity.AffiliateTag
            };
        }

        return new StoreConfig
        {
            Id = entity.StoreId,
            Name = entity.Name,
            DomainPatterns = domainPatterns,
            Selectors = selectors,
            IsBuiltIn = false,
            EntityId = entity.Id,
            CreatedAt = entity.CreatedAt,
            PriceLocale = entity.PriceLocale,
            RequiresJavaScript = entity.RequiresJavaScript,
            IsAutoCreated = entity.IsAutoCreated,
            CurrencyOverride = entity.CurrencyOverride,
            AffiliateParamName = entity.AffiliateParamName,
            AffiliateTag = entity.AffiliateTag,
            CustomUserAgent = entity.CustomUserAgent
        };
    }

    private static T? ReadJson<T>(string json, ref bool bad) where T : class
    {
        try
        {
            var value = JsonSerializer.Deserialize<T>(json);
            bad |= value is null;
            return value;
        }
        catch (JsonException)
        {
            bad = true;
            return null;
        }
    }

    private static string NormalizeHost(string host) => ScrapeHelpers.NormalizeHost(host);

    private static StoreConfig? FindMatchingConfig(IEnumerable<StoreConfig> configs, string host) =>
        configs.FirstOrDefault(config =>
            config.DomainPatterns.Select(NormalizeHost).Any(lowerPattern =>
                host == lowerPattern || host.EndsWith($".{lowerPattern}", StringComparison.Ordinal)));
}
