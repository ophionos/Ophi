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
                values.Add(jv.ToString());
            }
            return values;
        }
        catch
        {
            // Malformed JSON or evaluation failure — skip block
            return [];
        }
    }

    private sealed record Offer(string? Price, string? Availability)
    {
        public bool IsOutOfStock => Availability is not null && IsOutOfStockValue(Availability);
    }

    /// <summary>
    /// Enumerates the offer prices of every JSON-LD <c>Product</c> node, in document order: at any
    /// depth (so inside <c>@graph</c> or an array), with <c>@type</c> as a string or an array, and
    /// <c>offers</c> as an object or an array. Per offer it takes <c>price</c>, then <c>lowPrice</c>
    /// (AggregateOffer), then <c>priceSpecification.price</c> (of the first entry that has one).
    /// Offers of one product that are sold out come after the ones that can be bought.
    /// Anchored on the Product node because a plain <c>$..offers.price</c> also matches offers in an
    /// <c>ItemList</c> of related products, which some themes emit ahead of the product (#136).
    /// </summary>
    public static IEnumerable<string> ExtractProductOfferPrices(IEnumerable<string> jsonLdContents) =>
        ProductOffers(jsonLdContents, includeLists: true)
            .SelectMany(offers => offers.OrderBy(o => o.IsOutOfStock))
            .Select(o => o.Price)
            .OfType<string>();

    /// <summary>
    /// True when the page's product cannot be bought in any variant. The first product that states an
    /// availability decides; related products (in an <c>ItemList</c>, or after it) do not. Without a
    /// product, any out-of-stock value counts.
    /// </summary>
    public static bool IsOutOfStock(string[] jsonLdContents)
    {
        var product = ProductOffers(jsonLdContents, includeLists: false)
            .FirstOrDefault(offers => offers.Any(o => o.Availability != null));
        return product != null
            ? product.Where(o => o.Availability != null).All(o => o.IsOutOfStock)
            : ExtractAvailability(jsonLdContents).Any(IsOutOfStockValue);
    }

    private static bool IsOutOfStockValue(string availability) =>
        CommonSelectors.OutOfStockSchemaValues.Any(v => availability.Contains(v, StringComparison.OrdinalIgnoreCase));

    // One list per product. The variants of a ProductGroup are one product.
    private static IEnumerable<List<Offer>> ProductOffers(IEnumerable<string> jsonLdContents, bool includeLists)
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

            var products = new List<List<Offer>>();
            CollectProducts(root, products, includeLists);
            foreach (var offers in products)
                yield return offers;
        }
    }

    private static void CollectProducts(JsonNode? node, List<List<Offer>> products, bool includeLists)
    {
        switch (node)
        {
            case JsonArray array:
                foreach (var item in array)
                    CollectProducts(item, products, includeLists);
                break;

            case JsonObject obj when HasType(obj, "Product", "IndividualProduct"):
                products.Add(ReadOffers(obj["offers"]).ToList());
                break;

            case JsonObject obj when HasType(obj, "ProductGroup"):
                var variants = new List<List<Offer>>();
                CollectProducts(obj["hasVariant"], variants, includeLists);
                products.Add([.. ReadOffers(obj["offers"]), .. variants.SelectMany(v => v)]);
                break;

            case JsonObject obj when !includeLists && HasType(obj, "ItemList"):
                break;

            case JsonObject obj:
                foreach (var (_, child) in obj)
                    CollectProducts(child, products, includeLists);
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
                ScalarOrNull(offer["availability"]));

            // An AggregateOffer can list the offers it sums up.
            foreach (var inner in ReadOffers(offer["offers"]))
                yield return inner;
        }
    }

    // An object, or an array of them (unit price, list price...): the first scalar price.
    private static string? SpecificationPrice(JsonNode? specification) => specification switch
    {
        JsonObject obj => ScalarOrNull(obj["price"]),
        JsonArray array => array.OfType<JsonObject>().Select(o => ScalarOrNull(o["price"])).FirstOrDefault(p => p != null),
        _ => null
    };

    private static bool HasType(JsonObject node, params string[] types) => node["@type"] switch
    {
        JsonValue value => types.Contains(value.ToString()),
        JsonArray array => array.Any(t => t is JsonValue v && types.Contains(v.ToString())),
        _ => false
    };

    // Scalars only, for the same reason as MatchesInBlock.
    private static string? ScalarOrNull(JsonNode? node) =>
        node is JsonValue value ? value.ToString() : null;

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
            var normalized = raw.Trim().ToUpperInvariant();
            if (normalized.Length == 3) return normalized;
        }
        return null;
    }
}
