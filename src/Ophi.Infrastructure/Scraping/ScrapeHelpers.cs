using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
using Ophi.Infrastructure.Net;
using Ophi.Infrastructure.Persistence.Configurations;
using Ophi.Infrastructure.Scraping.Adapters;

namespace Ophi.Infrastructure.Scraping;

/// <summary>
/// Shared helpers used by both <see cref="ScrapingService"/> and <see cref="PlaywrightScrapingService"/>.
/// </summary>
internal static class ScrapeHelpers
{
    /// <summary>
    /// Bound on a single regex match. <c>PriceRegexPatterns</c> are user-authored (via
    /// CreateStore/UpdateStore/ImportStore) and are matched against a whole page — a
    /// catastrophically-backtracking pattern would otherwise pin a worker thread indefinitely.
    /// </summary>
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Bound on <see cref="RegexCache"/>. Patterns are user-authored, so an edited store config would
    /// otherwise leave its old compiled patterns in memory for the life of the process. Reaching the
    /// bound clears the cache; live patterns are recompiled on their next use.
    /// </summary>
    internal const int MaxCachedRegexes = 1000;

    private static readonly ConcurrentDictionary<string, Regex> RegexCache = new();

    internal static int CachedRegexCount => RegexCache.Count;

    /// <summary>
    /// Compiles and caches a user-supplied regex pattern with <see cref="RegexTimeout"/> applied.
    /// Lives here rather than on each service because the two had drifted: the HTTP scraper passed
    /// a timeout and the Playwright one did not, which made the latter's
    /// <see cref="RegexMatchTimeoutException"/> handlers unreachable.
    /// </summary>
    public static Regex GetOrCreateRegex(string pattern)
    {
        if (RegexCache.TryGetValue(pattern, out var cached))
            return cached;
        if (RegexCache.Count >= MaxCachedRegexes)
            RegexCache.Clear();
        return RegexCache.GetOrAdd(pattern, p => new Regex(p, RegexOptions.Compiled, RegexTimeout));
    }

    /// <summary>
    /// The price selectors to try, with the URL's stored selector first. Every stored selector is
    /// auto-detected (<c>SelectorType.Auto</c>), so one from <see cref="CommonSelectors.PriceSelectors"/>
    /// adds nothing but a pinned position: a URL that once matched <c>.price</c> would keep taking it
    /// ahead of the JSON-LD price, related-product card included (#136). Such a selector is dropped
    /// and the config's own order applies.
    /// </summary>
    public static string[] PriceSelectorsWith(string? storedSelector, StoreSelectorConfig config) =>
        storedSelector == null || CommonSelectors.PriceSelectors.Contains(storedSelector)
            ? config.PriceSelectors
            : [storedSelector, .. config.PriceSelectors];

    /// <summary>
    /// Parses a selector specification into selector and optional attribute name.
    /// Format: "selector" or "selector|attribute"
    /// </summary>
    public static (string Selector, string? AttributeName) ParseSelectorSpec(string selectorSpec)
    {
        var pipeIndex = selectorSpec.IndexOf('|');
        return pipeIndex > 0 ? (selectorSpec[..pipeIndex], selectorSpec[(pipeIndex + 1)..]) : (selectorSpec, null);
    }

    /// <summary>
    /// Resolves an image <c>src</c> against the page URL the way a browser does, keeping the page's
    /// scheme and port. Null when the result is not an http(s) URL that fits
    /// <c>Products.ImageUrl</c> (a lazy-load <c>data:</c> placeholder, for one): Postgres would reject
    /// the whole save, so the caller tries its next selector. Null for a local address too: the user's
    /// browser loads the image, so a page could aim it at the user's router.
    /// </summary>
    public static string? NormalizeImageUrl(string src, string baseUrl) =>
        Uri.TryCreate(baseUrl, UriKind.Absolute, out var page) && Uri.TryCreate(page, src, out var resolved)
        && (resolved.Scheme == Uri.UriSchemeHttp || resolved.Scheme == Uri.UriSchemeHttps)
        && resolved.AbsoluteUri.Length <= ProductConfiguration.ImageUrlMaxLength
        && (resolved.Host == page.Host || !IsLocalHost(resolved))
            ? resolved.AbsoluteUri
            : null;

    private static bool IsLocalHost(Uri uri) =>
        IPAddress.TryParse(uri.DnsSafeHost, out var address)
            ? AddressPolicy.IsBlocked(address)
            : !uri.Host.TrimEnd('.').Contains('.') || uri.Host.TrimEnd('.').EndsWith(".local", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Normalizes a URI host by lowercasing and stripping the "www." prefix.
    /// </summary>
    public static string NormalizeHost(string host) => Ophi.Domain.Services.SiteHost.Normalize(host);
}
