namespace Ophi.Domain.Services;

/// <summary>
/// Tells a corrected label from a real change of currency. Prices in currencies the scraper did not know
/// were stored as USD. When it learns one, "USD 4999" becomes "INR 4999": the same number, so the label was
/// wrong. A store that really switched would show a very different number.
/// </summary>
public static class MislabelledCurrency
{
    // One dollar is more than three of each, so a number within a factor of two cannot be a conversion.
    // EUR, GBP, CHF, CAD, AUD and the like are too close to the dollar to tell.
    private static readonly HashSet<string> FarFromDollar =
    [
        "INR", "PKR", "LKR", "SEK", "NOK", "DKK", "ISK", "PLN", "CZK", "HUF", "RON", "TRY", "UAH", "JPY", "CNY",
        "KRW", "THB", "MYR", "PHP", "IDR", "VND", "HKD", "TWD", "MXN", "BRL", "ZAR", "AED", "SAR"
    ];

    public static bool IsCorrection(string oldCurrency, decimal? oldPrice, string? newCurrency, decimal newPrice) =>
        oldCurrency == "USD"
        && newCurrency is not null && FarFromDollar.Contains(newCurrency)
        && oldPrice > 0
        && newPrice >= oldPrice / 2 && newPrice <= oldPrice * 2;
}
