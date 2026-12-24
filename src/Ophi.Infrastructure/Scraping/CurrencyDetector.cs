using System.Text.RegularExpressions;

namespace Ophi.Infrastructure.Scraping;

/// <summary>
/// Reads the currency of a price text. "$", "kr", "¥" and "Rs" are used by several countries, and many
/// prices have no symbol, so the currency of the site's country domain decides those.
/// </summary>
internal static partial class CurrencyDetector
{
    private const string Default = "USD";

    // Only domains that shops use for their country; .io, .co, .me, .tv and the like say nothing.
    private static readonly Dictionary<string, string> CurrencyByDomain = new(StringComparer.OrdinalIgnoreCase)
    {
        ["at"] = "EUR", ["be"] = "EUR", ["de"] = "EUR", ["ee"] = "EUR", ["es"] = "EUR", ["fi"] = "EUR",
        ["fr"] = "EUR", ["gr"] = "EUR", ["hr"] = "EUR", ["ie"] = "EUR", ["it"] = "EUR", ["lt"] = "EUR",
        ["lu"] = "EUR", ["lv"] = "EUR", ["nl"] = "EUR", ["pt"] = "EUR", ["si"] = "EUR", ["sk"] = "EUR",
        ["uk"] = "GBP", ["ch"] = "CHF", ["se"] = "SEK", ["no"] = "NOK", ["dk"] = "DKK", ["is"] = "ISK",
        ["pl"] = "PLN", ["cz"] = "CZK", ["hu"] = "HUF", ["ro"] = "RON", ["tr"] = "TRY", ["ua"] = "UAH",
        ["ca"] = "CAD", ["au"] = "AUD", ["nz"] = "NZD", ["sg"] = "SGD", ["hk"] = "HKD", ["tw"] = "TWD",
        ["mx"] = "MXN", ["br"] = "BRL", ["in"] = "INR", ["pk"] = "PKR", ["lk"] = "LKR", ["jp"] = "JPY",
        ["cn"] = "CNY", ["kr"] = "KRW", ["th"] = "THB", ["my"] = "MYR", ["ph"] = "PHP", ["id"] = "IDR",
        ["vn"] = "VND", ["za"] = "ZAR", ["il"] = "ILS", ["ae"] = "AED", ["sa"] = "SAR"
    };

    // Longer dollar prefixes first: "US$" also contains "S$".
    private static readonly (string Symbol, string Currency)[] Symbols =
    [
        ("US$", "USD"), ("CA$", "CAD"), ("C$", "CAD"), ("AU$", "AUD"), ("A$", "AUD"), ("NZ$", "NZD"),
        ("HK$", "HKD"), ("NT$", "TWD"), ("MX$", "MXN"), ("R$", "BRL"), ("S$", "SGD"),
        ("£", "GBP"), ("€", "EUR"), ("₹", "INR"), ("₩", "KRW"), ("₺", "TRY"), ("₪", "ILS"), ("₫", "VND"),
        ("฿", "THB"), ("₴", "UAH"), ("₱", "PHP"), ("円", "JPY"), ("元", "CNY"),
        ("zł", "PLN"), ("Kč", "CZK")
    ];

    private static readonly string[] Dollars = ["USD", "CAD", "AUD", "NZD", "SGD", "HKD", "TWD", "MXN"];
    private static readonly string[] Crowns = ["SEK", "NOK", "DKK", "ISK"];
    private static readonly string[] Rupees = ["INR", "PKR", "LKR"];
    private static readonly string[] Yen = ["JPY", "CNY"];

    /// <summary>The currency of the country domain in <paramref name="url"/>, or null when it has none.</summary>
    public static string? ForSite(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
            ? CurrencyByDomain.GetValueOrDefault(uri.Host[(uri.Host.LastIndexOf('.') + 1)..])
            : null;

    public static string Detect(string priceText, string? siteCurrency)
    {
        if (CodePattern().Match(priceText) is { Success: true } code)
            return code.Value;

        foreach (var (symbol, currency) in Symbols)
        {
            if (priceText.Contains(symbol, StringComparison.Ordinal))
                return currency;
        }

        if (priceText.Contains('$')) return OneOf(Dollars, siteCurrency);
        if (priceText.Contains('¥')) return OneOf(Yen, siteCurrency);
        if (CrownPattern().IsMatch(priceText)) return OneOf(Crowns, siteCurrency);
        if (RupeePattern().IsMatch(priceText)) return OneOf(Rupees, siteCurrency);
        if (ForintPattern().IsMatch(priceText)) return "HUF";

        return siteCurrency ?? Default;
    }

    // The first one is used most on sites that do not say which.
    private static string OneOf(string[] sharedBy, string? siteCurrency) =>
        siteCurrency is not null && sharedBy.Contains(siteCurrency) ? siteCurrency : sharedBy[0];

    [GeneratedRegex(@"(?<!\p{L})(?:USD|EUR|GBP|CHF|SEK|NOK|DKK|ISK|PLN|CZK|HUF|RON|TRY|UAH|CAD|AUD|NZD|SGD|HKD|TWD|MXN|BRL|INR|PKR|LKR|JPY|CNY|KRW|THB|MYR|PHP|IDR|VND|ZAR|ILS|AED|SAR)(?!\p{L})")]
    private static partial Regex CodePattern();

    [GeneratedRegex(@"(?<!\p{L})kr(?!\p{L})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CrownPattern();

    [GeneratedRegex(@"(?<!\p{L})Rs(?!\p{L})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RupeePattern();

    [GeneratedRegex(@"[0-9]\s?Ft(?!\p{L})")]
    private static partial Regex ForintPattern();
}
