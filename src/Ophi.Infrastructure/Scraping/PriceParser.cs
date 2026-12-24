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
    /// <returns>Parsed amount and detected currency, or null if parsing fails.</returns>
    public static (decimal Amount, string Currency)? Parse(string? priceText, string? priceLocale = "en-US",
        string? siteCurrency = null)
    {
        if (string.IsNullOrWhiteSpace(priceText))
            return null;

        var currency = CurrencyDetector.Detect(priceText, siteCurrency);

        // An element can hold the same price twice (once for screen readers) or several prices ("was $35 now
        // $25"). Which of several is the price is unknown, so the caller must try its next selector.
        decimal? price = null;
        foreach (Match token in AmountPattern().Matches(priceText))
        {
            if (ParseAmount(token, priceLocale) is not { } amount) return null;
            if (price is not null && price != amount) return null;
            price = amount;
        }

        return price is { } value ? AsPrice(value, currency) : null;
    }

    private static decimal? ParseAmount(Match token, string? priceLocale)
    {
        var digits = GroupingPattern().Replace(token.Groups["number"].Value, "");

        string normalized;
        if (token.Groups["whole"].Success)
        {
            // "1.299,-": the dash stands for the decimals, so every separator before it is grouping.
            normalized = digits.Replace(".", "").Replace(",", "");
        }
        else
        {
            var format = DetectFormat(digits);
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
        amount > 0 ? (amount, currency) : null;

    private enum NumberFormat { UsUk, European, Ambiguous }

    /// <summary>
    /// Detects number format from the string structure when unambiguous.
    /// </summary>
    private static NumberFormat DetectFormat(string cleaned)
    {
        var hasComma = cleaned.Contains(',');
        var hasPeriod = cleaned.Contains('.');

        if (hasComma && hasPeriod)
        {
            // Both present: the last separator is the decimal separator
            var lastComma = cleaned.LastIndexOf(',');
            var lastPeriod = cleaned.LastIndexOf('.');
            return lastComma > lastPeriod ? NumberFormat.European : NumberFormat.UsUk;
        }

        if (hasComma && !hasPeriod)
        {
            // Only commas: check if it looks like a decimal separator
            // "499,90" or "1499,99" → comma is decimal (1-2 trailing digits)
            // "1,299" → comma is thousands (3 trailing digits)
            var commaMatch = TrailingCommaPattern().Match(cleaned);
            if (commaMatch.Success)
            {
                var afterComma = commaMatch.Groups[1].Value;
                return afterComma.Length <= 2 ? NumberFormat.European : NumberFormat.UsUk;
            }
        }

        if (hasPeriod && !hasComma)
        {
            // Only periods: apply same heuristic as commas
            // "3.59" or "649.00" → period is decimal (1-2 trailing digits)
            // "1.299" → period could be thousands (3 trailing digits) — ambiguous
            var periodMatch = TrailingPeriodPattern().Match(cleaned);
            if (periodMatch.Success)
            {
                var afterPeriod = periodMatch.Groups[1].Value;
                if (afterPeriod.Length <= 2)
                    return NumberFormat.UsUk;
            }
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
        (?<minus>[-\u2212]\s*\p{Sc}?\s*)?
        (?<number>
            [0-9]{1,3}(?<group>[\s'\u2019])[0-9]{3}(?:\k<group>[0-9]{3})*(?![0-9])(?:[.,][0-9]+)?
          | [0-9]+(?:[.,][0-9]+)*
          | (?<![\p{L}0-9])[.,][0-9]{1,2}(?![0-9.,])
        )
        (?<whole>[.,]\s?[-\u2013\u2014])?
        """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex AmountPattern();

    [GeneratedRegex(@"[\s'\u2019]")]
    private static partial Regex GroupingPattern();

    /// <summary>
    /// Matches the portion after the last comma: e.g., "499,90" captures "90".
    /// </summary>
    [GeneratedRegex(@",(\d+)$")]
    private static partial Regex TrailingCommaPattern();

    /// <summary>
    /// Matches the portion after the last period: e.g., "3.59" captures "59".
    /// </summary>
    [GeneratedRegex(@"\.(\d+)$")]
    private static partial Regex TrailingPeriodPattern();
}
