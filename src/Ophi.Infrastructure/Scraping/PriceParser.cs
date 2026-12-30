using System.Globalization;
using System.Text.RegularExpressions;

namespace Ophi.Infrastructure.Scraping;

/// <summary>
/// Shared utility for locale-aware price parsing.
/// Determines the decimal separator from the locale's CultureInfo, then normalizes
/// the numeric string to invariant format for reliable parsing.
/// When the locale is ambiguous (e.g., en-US default), applies heuristics to detect
/// European-style comma-decimal formats.
/// </summary>
public static partial class PriceParser
{
    /// <summary>
    /// Parses a price string using the specified locale for number formatting.
    /// </summary>
    /// <param name="priceText">Raw price text (e.g., "1.299,99 €", "$649.00")</param>
    /// <param name="priceLocale">BCP 47 locale string (e.g., "pt-PT", "en-US"). Defaults to "en-US".</param>
    /// <param name="siteCurrency">What the site's country uses (<see cref="CurrencyDetector.ForSite"/>), for a text that does not say.</param>
    /// <param name="fromJsonLd">
    /// schema.org prices have a decimal point, so "499.000" is not read as thousands because of its currency.
    /// The store's <paramref name="priceLocale"/> still can: a user sets it for a shop that ignores the rule.
    /// </param>
    /// <returns>Parsed amount and detected currency, or null if parsing fails.</returns>
    public static (decimal Amount, string Currency)? Parse(string? priceText, string? priceLocale = "en-US",
        string? siteCurrency = null, bool fromJsonLd = false)
    {
        if (string.IsNullOrWhiteSpace(priceText))
            return null;

        var currency = CurrencyDetector.Detect(priceText, siteCurrency);

        // An element can hold the same price twice (once for screen readers) or several prices ("was $35 now
        // $25"). Which of several is the price is unknown, so the caller must try its next selector.
        decimal? price = null;
        foreach (Match token in AmountPattern().Matches(priceText))
        {
            // "20% OFF" is a discount, and the text around it does not say what it is taken from.
            if (token.Groups["percent"].Success) return null;
            if (ParseAmount(token, priceLocale, !fromJsonLd && DotGroupingCurrencies.Contains(currency)) is not { } amount) return null;
            if (price is not null && price != amount) return null;
            price = amount;
        }

        return price is { } value ? AsPrice(value, currency) : null;
    }

    private static decimal? ParseAmount(Match token, string? priceLocale, bool dotGroups)
    {
        var digits = GroupingPattern().Replace(token.Groups["number"].Value, "");

        string normalized;
        if (token.Groups["whole"].Success && !CentsPattern().IsMatch(digits))
        {
            // "1.299,-": the dash stands for the decimals, so every separator before it is grouping.
            normalized = digits.Replace(".", "").Replace(",", "");
        }
        else
        {
            var format = DetectFormat(digits, dotGroups);
            if (format == NumberFormat.Ambiguous)
            {
                format = GetCulture(priceLocale).NumberFormat.NumberDecimalSeparator == ","
                    ? NumberFormat.European : NumberFormat.UsUk;
            }
            normalized = NormalizeWithFormat(digits, format);
        }

        if (!decimal.TryParse(normalized, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount))
            return null;
        return token.Groups["minus"].Success ? -amount : amount;
    }

    /// <summary>
    /// Gates a successfully-parsed number on actually being a price. Scraped pages routinely yield
    /// savings/discount elements ("-$15.00") and placeholders ("$0.00") that parse cleanly but are
    /// not prices — so <see cref="AmountPattern"/> keeps a minus sign in front of the number.
    /// Returning null makes every caller treat it as "this selector produced nothing" and fall
    /// through to the next selector/JSONPath/regex, instead of recording a non-positive price that
    /// would win the cross-URL MIN in <c>ProductPriceAggregator</c> and fire every "below X" alert.
    /// </summary>
    private static (decimal Amount, string Currency)? AsPrice(decimal amount, string currency) =>
        // Two decimals, as the columns keep: an unrounded 82.6446 never equals the stored 82.64, so every
        // check recorded a price change.
        Math.Round(amount, 2, MidpointRounding.AwayFromZero) is > 0 and <= MaxPrice and var price ? (price, currency) : null;

    // What the numeric(18,2) columns hold. A longer number is an article code, and could not be saved.
    private const decimal MaxPrice = 9_999_999_999_999_999.99m;

    // Currencies whose shops write thousands with a dot ("1.299 €"). Those that write a decimal point
    // (dollars, pounds, francs) stay out: there "1.299" is a number with three decimals.
    private static readonly HashSet<string> DotGroupingCurrencies =
        ["EUR", "DKK", "NOK", "SEK", "ISK", "PLN", "CZK", "HUF", "RON", "TRY", "BRL", "IDR", "VND"];

    private enum NumberFormat { UsUk, European, Ambiguous }

    /// <summary>
    /// Detects number format from the string structure when unambiguous.
    /// </summary>
    private static NumberFormat DetectFormat(string cleaned, bool dotGroups)
    {
        var lastComma = cleaned.LastIndexOf(',');
        var lastPeriod = cleaned.LastIndexOf('.');

        // Both present: the last separator is the decimal separator
        if (lastComma >= 0 && lastPeriod >= 0)
            return lastComma > lastPeriod ? NumberFormat.European : NumberFormat.UsUk;

        if (lastComma >= 0)
        {
            // "499,90", "82,6446" → decimal; "1,299" and "1,299,000" → thousands
            return cleaned.IndexOf(',') == lastComma && cleaned.Length - lastComma - 1 != 3
                ? NumberFormat.European : NumberFormat.UsUk;
        }

        if (lastPeriod >= 0)
        {
            // A number has one decimal point, so several are thousands: "1.299.000"
            if (cleaned.IndexOf('.') != lastPeriod)
                return NumberFormat.European;
            // "649.00", "82.6446" → decimal, whatever the locale
            if (cleaned.Length - lastPeriod - 1 != 3)
                return NumberFormat.UsUk;
            // "1.299" is 1299 where shops group with a dot; "0.299" cannot be
            if (dotGroups && cleaned[0] is not ('0' or '.'))
                return NumberFormat.European;
        }

        // No separators or ambiguous — defer to locale
        return NumberFormat.Ambiguous;
    }

    private static string NormalizeWithFormat(string digits, NumberFormat format) =>
        format == NumberFormat.European
            ? digits.Replace(".", "").Replace(",", ".")
            : digits.Replace(",", "");

    private static CultureInfo GetCulture(string? priceLocale)
    {
        if (string.IsNullOrEmpty(priceLocale))
            return CultureInfo.GetCultureInfo("en-US");

        try
        {
            return CultureInfo.GetCultureInfo(priceLocale);
        }
        catch (CultureNotFoundException)
        {
            return CultureInfo.GetCultureInfo("en-US");
        }
    }

    /// <summary>
    /// One amount: digits grouped by a space of any kind or an apostrophe, digits with dots and commas, or
    /// bare cents (".99"). A dot after a letter ("Rs.499") belongs to the word, not the number.
    /// "minus" is a sign before the number or its currency symbol; "whole" is a ",-" or ".–" after it.
    /// </summary>
    [GeneratedRegex("""
        (?<minus>[-\u2212]\s*(?:\p{Sc}\s*)?)?
        (?<number>
            [0-9]{1,3}(?<group>[\s'\u2019])[0-9]{3}(?:\k<group>[0-9]{3})*(?![0-9])(?:[.,][0-9]+)?
          | [0-9]+(?:[.,][0-9]+)*
          | (?<![\p{L}0-9])[.,][0-9]{1,2}(?![0-9.,])
        )
        (?<whole>[.,]\s?[-\u2013\u2014])?
        (?<percent>\s?%)?
        """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex AmountPattern();

    [GeneratedRegex(@"[\s'\u2019]")]
    private static partial Regex GroupingPattern();

    [GeneratedRegex("[.,][0-9]{2}$")]
    private static partial Regex CentsPattern();
}
