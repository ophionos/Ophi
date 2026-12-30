using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using AngleSharp.Dom;
using Json.Path;
using Ophi.Infrastructure.Scraping.Adapters;

namespace Ophi.Infrastructure.Scraping;

/// <summary>
/// Extracts values from JSON-LD content using JSONPath expressions.
/// Shared between ScrapingService (AngleSharp) and PlaywrightScrapingService.
/// </summary>
internal static class JsonPathExtractor
{
    /// <summary>
    /// Evaluates a single JSONPath expression against a collection of JSON-LD content strings.
    /// Returns the first scalar match, or null if none is found. Shares
    /// <see cref="MatchesInBlock"/> with <see cref="ExtractAll"/> so both apply the same
    /// scalar-only rule and both scan every match in a block rather than only the first.
    /// </summary>
    public static string? Extract(IEnumerable<string> jsonLdContents, string jsonPathExpression)
    {
        if (!JsonPath.TryParse(jsonPathExpression, out var path))
            return null;

        foreach (var content in jsonLdContents)
        {
            var matches = MatchesInBlock(content, path);
            if (matches.Count > 0)
                return matches[0];
        }

        return null;
    }

    /// <summary>
    /// Tries multiple JSONPath expressions in order, returning the first successful match.
    /// </summary>
    public static string? ExtractFirst(IEnumerable<string> jsonLdContents, string[] jsonPaths)
    {
        var contents = jsonLdContents as string[] ?? jsonLdContents.ToArray();

        foreach (var path in jsonPaths)
        {
            var result = Extract(contents, path);
            if (result != null)
                return result;
        }

        return null;
    }

    /// <summary>
    /// Extracts all JSON-LD text contents from an AngleSharp document.
    /// </summary>
    public static string[] GetJsonLdContents(IDocument document)
    {
        var scripts = document.QuerySelectorAll("script[type='application/ld+json']");
        return scripts
            .Select(s => s.TextContent)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .ToArray();
    }

    /// <summary>
    /// Enumerates every string-valued match for <paramref name="jsonPathExpression"/> across all
    /// JSON-LD blocks. Use this when the question is "does *any* match satisfy a predicate" rather
    /// than "what is the first match" — see <see cref="ExtractAvailability"/> and
    /// <see cref="ExtractCurrencyCode"/> for usage.
    /// </summary>
    public static IEnumerable<string> ExtractAll(IEnumerable<string> jsonLdContents, string jsonPathExpression)
    {
        if (!JsonPath.TryParse(jsonPathExpression, out var path))
            yield break;

        foreach (var content in jsonLdContents)
        {
            foreach (var match in MatchesInBlock(content, path))
                yield return match;
        }
    }

    private static List<string> MatchesInBlock(string content, JsonPath path)
    {
        try
        {
            var node = JsonNode.Parse(content);
            if (node == null) return [];

            var result = path.Evaluate(node);
            if (result.Matches is not { Count: > 0 }) return [];

            var values = new List<string>(result.Matches.Count);
            foreach (var pm in result.Matches)
            {
                // Only scalars count as a match. A structural node used to be stringified via
                // ToJsonString().Trim('"'), which fed PriceParser things like "[10,20]" — the
                // brackets get stripped and the European-comma heuristic reads the rest as the
                // decimal 10.20, a fabricated price that is neither bound. Every value these paths
                // legitimately target (price, availability, currency, name) is scalar.
                if (pm.Value is not JsonValue jv) continue;
                values.Add(ScalarText(jv));
            }
            return values;
        }
        catch
        {
            // Malformed JSON or evaluation failure — skip block
            return [];
        }
    }

    /// <summary>The price text of an offer and the ISO code it is in, when the offer states one.</summary>
    internal readonly record struct OfferPrice(string Price, string? Currency);

    private sealed record Offer(string? Price, string? Availability, string? Currency, string? Url)
    {
        public bool IsOutOfStock => Availability is not null && IsOutOfStockValue(Availability);
    }

    /// <summary>
    /// Enumerates the offer prices of every JSON-LD <c>Product</c> node, in document order: at any
    /// depth (so inside <c>@graph</c> or an array), with <c>@type</c> as a string or an array, and
    /// <c>offers</c> as an object or an array. Per offer it takes <c>price</c>, then <c>lowPrice</c>
    /// (AggregateOffer), then <c>priceSpecification.price</c> (of the first entry that has one).
    /// The page's own products come before those in an <c>ItemList</c>. Within a product, the offer that
    /// <paramref name="pageUrl"/> selects (<c>?variant=</c>) comes first, and sold-out offers come last.
    /// Anchored on the Product node because a plain <c>$..offers.price</c> also matches offers in an
    /// <c>ItemList</c> of related products, which some themes emit ahead of the product (#136).
    /// Each price keeps the currency of its own offer: a page can sell in several.
    /// </summary>
    public static IEnumerable<OfferPrice> ExtractProductOfferPrices(
        IEnumerable<string> jsonLdContents, string? pageUrl = null) =>
        ProductOffers(jsonLdContents, includeLists: true)
            .OrderBy(product => product.InList)
            .SelectMany(product => product.Offers
                .OrderByDescending(o => Selects(o, product.Offers, pageUrl))
                .ThenBy(o => o.IsOutOfStock))
            .Where(o => o.Price != null)
            .Select(o => new OfferPrice(o.Price!, o.Currency));

    // Many shops give every offer the address of the page, which selects none of them.
    private static bool Selects(Offer offer, List<Offer> offers, string? pageUrl)
    {
        if (pageUrl == null || !SameAddress(offer.Url, pageUrl)) return false;
        return offers.Count(o => SameAddress(o.Url, pageUrl)) == 1;
    }

    private static bool SameAddress(string? offerUrl, string pageUrl) =>
        offerUrl != null
        && Uri.TryCreate(pageUrl, UriKind.Absolute, out var page)
        && Uri.TryCreate(page, offerUrl, out var offer)
        && ProductUrlKey.For(offer.AbsoluteUri) == ProductUrlKey.For(page.AbsoluteUri);

    /// <summary>
    /// True when the page's product cannot be bought in any variant. The first product that states an
    /// availability decides; related products (in an <c>ItemList</c>, or after it) do not. Without a
    /// product, any out-of-stock value counts.
    /// </summary>
    public static bool IsOutOfStock(string[] jsonLdContents)
    {
        var product = ProductOffers(jsonLdContents, includeLists: false)
            .Select(p => p.Offers)
            .FirstOrDefault(offers => offers.Any(o => o.Availability != null));
        return product != null
            ? product.Where(o => o.Availability != null).All(o => o.IsOutOfStock)
            : ExtractAvailability(jsonLdContents).Any(IsOutOfStockValue);
    }

    private static bool IsOutOfStockValue(string availability) =>
        CommonSelectors.OutOfStockSchemaValues.Any(v => availability.Contains(v, StringComparison.OrdinalIgnoreCase));

    private sealed record ProductNode(List<Offer> Offers, bool InList);

    // One node per product. The variants of a ProductGroup are one product.
    private static IEnumerable<ProductNode> ProductOffers(IEnumerable<string> jsonLdContents, bool includeLists)
    {
        foreach (var content in jsonLdContents)
        {
            JsonNode? root;
            try
            {
                root = JsonNode.Parse(content);
            }
            catch
            {
                continue;
            }

            var products = new List<ProductNode>();
            CollectProducts(root, products, includeLists);
            foreach (var product in products)
                yield return product;
        }
    }

    private static void CollectProducts(
        JsonNode? node, List<ProductNode> products, bool includeLists, bool inList = false)
    {
        switch (node)
        {
            case JsonArray array:
                foreach (var item in array)
                    CollectProducts(item, products, includeLists, inList);
                break;

            case JsonObject obj when HasType(obj, "Product", "IndividualProduct"):
                products.Add(new(ReadOffers(obj["offers"]).ToList(), inList));
                break;

            case JsonObject obj when HasType(obj, "ProductGroup"):
                var variants = new List<ProductNode>();
                CollectProducts(obj["hasVariant"], variants, includeLists);
                products.Add(new([.. ReadOffers(obj["offers"]), .. variants.SelectMany(v => v.Offers)], inList));
                break;

            case JsonObject obj when !includeLists && HasType(obj, "ItemList"):
                break;

            case JsonObject obj:
                inList |= HasType(obj, "ItemList");
                foreach (var (_, child) in obj)
                    CollectProducts(child, products, includeLists, inList);
                break;
        }
    }

    private static IEnumerable<Offer> ReadOffers(JsonNode? offers)
    {
        // Not `cond ? array : [offers]`: that types the literal as a JsonArray, and adding a
        // node that already has a parent throws.
        IEnumerable<JsonNode?> offerList = offers is JsonArray offerArray ? offerArray : new[] { offers };
        foreach (var offer in offerList.OfType<JsonObject>())
        {
            yield return new Offer(
                ScalarOrNull(offer["price"]) ?? ScalarOrNull(offer["lowPrice"]) ?? SpecificationPrice(offer["priceSpecification"]),
                ScalarOrNull(offer["availability"]),
                CurrencyCode(ScalarOrNull(offer["priceCurrency"])) ?? SpecificationCurrency(offer["priceSpecification"]),
                ScalarOrNull(offer["url"]));

            // An AggregateOffer can list the offers it sums up.
            foreach (var inner in ReadOffers(offer["offers"]))
                yield return inner;
        }
    }

    // An object, or an array of them: the first one with a price that is not the former (struck-through) price.
    private static JsonObject? CurrentSpecification(JsonNode? specification)
    {
        IEnumerable<JsonNode?> specifications = specification is JsonArray array ? array : new[] { specification };
        return specifications.OfType<JsonObject>().FirstOrDefault(s =>
            ScalarOrNull(s["price"]) != null
            && !FormerPriceTypes.Any(t => ScalarOrNull(s["priceType"])?.EndsWith(t, StringComparison.OrdinalIgnoreCase) == true));
    }

    private static readonly string[] FormerPriceTypes = ["StrikethroughPrice", "ListPrice", "SRP", "MSRP"];

    private static string? SpecificationPrice(JsonNode? specification) =>
        ScalarOrNull(CurrentSpecification(specification)?["price"]);

    private static string? SpecificationCurrency(JsonNode? specification) =>
        CurrencyCode(ScalarOrNull(CurrentSpecification(specification)?["priceCurrency"]));

    private static bool HasType(JsonObject node, params string[] types) => node["@type"] switch
    {
        JsonValue value => types.Contains(value.ToString()),
        JsonArray array => array.Any(t => t is JsonValue v && types.Contains(v.ToString())),
        _ => false
    };

    // Scalars only, for the same reason as MatchesInBlock.
    private static string? ScalarOrNull(JsonNode? node) =>
        node is JsonValue value ? ScalarText(value) : null;

    // A JSON number has a decimal point, whatever the shop's locale. With three decimals its text would read
    // as thousands ("499.000"), so it is written with two.
    private static string ScalarText(JsonValue value) =>
        value.GetValueKind() == JsonValueKind.Number
        && value.ToString() is var text && text.Contains('.')
        && decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            ? Math.Round(number, 2, MidpointRounding.AwayFromZero).ToString("F2", CultureInfo.InvariantCulture)
            : value.ToString();

    // "Rs." also has three characters.
    internal static string? CurrencyCode(string? raw) =>
        raw?.Trim().ToUpperInvariant() is { Length: 3 } code && code.All(char.IsAsciiLetterUpper) ? code : null;

    /// <summary>
    /// Enumerates every Schema.org availability value found in JSON-LD blocks (recursive descent).
    /// Only for pages without a Product node; see <see cref="IsOutOfStock"/>.
    /// </summary>
    public static IEnumerable<string> ExtractAvailability(IEnumerable<string> jsonLdContents) =>
        ExtractAll(jsonLdContents, "$..availability");

    /// <summary>
    /// Extracts the ISO 4217 currency code from JSON-LD blocks. Iterates every <c>$..priceCurrency</c>
    /// match across every block and returns the first one that normalizes to a 3-letter code,
    /// so a stray non-conforming value in one block doesn't mask a valid code in a sibling block.
    /// </summary>
    public static string? ExtractCurrencyCode(IEnumerable<string> jsonLdContents)
    {
        foreach (var raw in ExtractAll(jsonLdContents, "$..priceCurrency"))
        {
            if (CurrencyCode(raw) is { } code) return code;
        }
        return null;
    }
}
