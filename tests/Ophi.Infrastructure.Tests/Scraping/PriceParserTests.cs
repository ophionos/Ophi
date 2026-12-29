using System.Globalization;
using FluentAssertions;
using Ophi.Infrastructure.Scraping;

namespace Ophi.Infrastructure.Tests.Scraping;

public class PriceParserTests
{
    // Attribute arguments cannot be decimal, so expected amounts arrive as double literals. .NET 11
    // converts double to decimal with the exact binary value (499.9 -> 499.8999999999999772...), so
    // convert through the shortest round-trip string instead: 499.9 -> "499.9" -> 499.9m.
    private static decimal Dec(double literal) =>
        decimal.Parse(literal.ToString("R", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    [Theory]
    // Portuguese/European locales (comma decimal, period thousands)
    [InlineData("649,00", "pt-PT", 649.00)]
    [InlineData("1.299,99", "pt-PT", 1299.99)]
    [InlineData("1.299,99 €", "pt-PT", 1299.99)]
    [InlineData("€1.299,99", "pt-PT", 1299.99)]
    [InlineData("10,50", "de-DE", 10.50)]
    [InlineData("999,90 €", "fr-FR", 999.90)]
    // US/UK locales (period decimal, comma thousands)
    [InlineData("1,299.99", "en-US", 1299.99)]
    [InlineData("$1,299.99", "en-US", 1299.99)]
    [InlineData("649.00", "en-US", 649.00)]
    [InlineData("£1,299.99", "en-GB", 1299.99)]
    // Null/default locale falls back to en-US behavior
    [InlineData("1,299.99", null, 1299.99)]
    [InlineData("649.00", null, 649.00)]
    public void ParsePrice_WithLocale_ReturnsCorrectAmount(string priceText, string? locale, double expectedAmount)
    {
        var result = PriceParser.Parse(priceText, locale);

        result.Should().NotBeNull();
        result.Value.Amount.Should().Be(Dec(expectedAmount));
    }

    [Theory]
    [InlineData("$99.99", "USD")]
    [InlineData("£49.99", "GBP")]
    [InlineData("€29.99", "EUR")]
    [InlineData("¥1000", "JPY")]
    [InlineData("99.99", "USD")] // default
    public void ParsePrice_DetectsCurrency(string priceText, string expectedCurrency)
    {
        var result = PriceParser.Parse(priceText);

        result.Should().NotBeNull();
        result.Value.Currency.Should().Be(expectedCurrency);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("no price here")]
    public void ParsePrice_WithInvalidInput_ReturnsNull(string? priceText)
    {
        var result = PriceParser.Parse(priceText);

        result.Should().BeNull();
    }

    [Theory]
    [InlineData("649,00 €", "pt-PT", "EUR")]
    [InlineData("$1,299.99", "en-US", "USD")]
    [InlineData("£49,99", "en-GB", "GBP")]
    public void ParsePrice_WithLocaleAndCurrencySymbol_ReturnsCorrectCurrency(
        string priceText, string locale, string expectedCurrency)
    {
        var result = PriceParser.Parse(priceText, locale);

        result.Should().NotBeNull();
        result.Value.Currency.Should().Be(expectedCurrency);
    }

    [Fact]
    public void ParsePrice_SimpleInteger_ReturnsWholeNumber()
    {
        var result = PriceParser.Parse("649");

        result.Should().NotBeNull();
        result.Value.Amount.Should().Be(649m);
    }

    #region Auto-detection heuristic (comma-decimal without explicit locale)

    [Theory]
    // Comma + 1-2 trailing digits → European decimal (even with en-US locale)
    [InlineData("499,90", "en-US", 499.90)]
    [InlineData("EUR 499,90", "en-US", 499.90)]
    [InlineData("499,9", "en-US", 499.9)]
    [InlineData("1499,99", "en-US", 1499.99)]
    // Both separators present → last separator is decimal
    [InlineData("1.299,99", "en-US", 1299.99)]
    [InlineData("1,299.99", "pt-PT", 1299.99)]
    // Comma + 3 trailing digits → US thousands separator
    [InlineData("1,299", "en-US", 1299)]
    public void ParsePrice_AutoDetectsFormat_RegardlessOfLocale(string priceText, string locale, double expected)
    {
        var result = PriceParser.Parse(priceText, locale);

        result.Should().NotBeNull();
        result.Value.Amount.Should().Be(Dec(expected));
    }

    [Theory]
    // eBay-style European prices that were previously mishandled
    [InlineData("499,90 €", "en-US", 499.90)]
    [InlineData("€ 1.299,99", "en-US", 1299.99)]
    [InlineData("29,99 €", "en-US", 29.99)]
    public void ParsePrice_EbayEuropeanPrices_ParsedCorrectlyWithDefaultLocale(
        string priceText, string locale, double expected)
    {
        var result = PriceParser.Parse(priceText, locale);

        result.Should().NotBeNull();
        result.Value.Amount.Should().Be(Dec(expected));
    }

    [Theory]
    // Period with 1-2 trailing digits should be detected as decimal (US/UK format)
    // even when locale is European — fixes JSON-LD/content attribute values like "3.59"
    [InlineData("3.59", "pt-PT", 3.59)]
    [InlineData("649.00", "pt-PT", 649.00)]
    [InlineData("99.9", "de-DE", 99.9)]
    [InlineData("1234.50", "fr-FR", 1234.50)]
    public void ParsePrice_PeriodDecimalWithEuropeanLocale_DetectsAsUsUkFormat(
        string priceText, string locale, double expected)
    {
        var result = PriceParser.Parse(priceText, locale);

        result.Should().NotBeNull();
        result.Value.Amount.Should().Be(Dec(expected));
    }

    [Theory]
    // Period with 3 trailing digits remains ambiguous — locale decides
    // "1.299" with pt-PT → 1299 (period is thousands separator)
    [InlineData("1.299", "pt-PT", 1299)]
    // "1.299" with en-US → 1.30 (period is decimal separator, stored with two decimals)
    [InlineData("1.299", "en-US", 1.30)]
    public void ParsePrice_PeriodWithThreeTrailingDigits_DeferToLocale(
        string priceText, string locale, double expected)
    {
        var result = PriceParser.Parse(priceText, locale);

        result.Should().NotBeNull();
        result.Value.Amount.Should().Be(Dec(expected));
    }

    #endregion

    #region Non-positive values

    [Theory]
    // A savings/discount element ("-$15.00") or a placeholder ("$0.00") parses numerically but is
    // not a price. Returning null makes callers skip to the next selector instead of persisting a
    // negative or zero headline price (which would win the cross-URL MIN and fire every alert).
    [InlineData("-20.00", "en-US")]
    [InlineData("Save -$15.00", "en-US")]
    [InlineData("-1.299,99 €", "de-DE")]
    [InlineData("-0.01", "en-US")]
    [InlineData("$0.00", "en-US")]
    [InlineData("0", "en-US")]
    [InlineData("0,00 €", "pt-PT")]
    public void ParsePrice_WithNonPositiveValue_ReturnsNull(string priceText, string locale)
    {
        var result = PriceParser.Parse(priceText, locale);

        result.Should().BeNull();
    }

    [Fact]
    public void ParsePrice_WithSmallestPositiveValue_StillParses()
    {
        var result = PriceParser.Parse("0.01", "en-US");

        result.Should().NotBeNull();
        result.Value.Amount.Should().Be(0.01m);
    }

    #endregion

    [Theory]
    // The dot of an abbreviation is not a decimal separator: "Rs. 499" was read as 0.499.
    [InlineData("Rs. 499", "en-US", 499)]
    [InlineData("Rs. 1,299", "en-US", 1299)]
    [InlineData("Rs. 1,299.00", "en-US", 1299)]
    [InlineData("Rs.499.50", "en-US", 499.5)]
    [InlineData("1.299,00 kr.", "da-DK", 1299)]
    // French grouping is U+202F, Swiss an apostrophe, others a thin space.
    [InlineData("1\u202F299,00 \u20AC", "en-US", 1299)]
    [InlineData("1\u2009299,00 \u20AC", "fr-FR", 1299)]
    [InlineData("1 299,00 \u20AC", "en-US", 1299)]
    [InlineData("CHF 1'299.50", "de-CH", 1299.5)]
    [InlineData("1\u2019299.50", "de-CH", 1299.5)]
    // ",-" and ".-" mean "no decimals".
    [InlineData("49,-", "en-US", 49)]
    [InlineData("1.299,-", "de-DE", 1299)]
    [InlineData("CHF 49.\u2013", "de-CH", 49)]
    [InlineData("1,234,567.89", "en-US", 1234567.89)]
    [InlineData(".99", "en-US", 0.99)]
    public void ParsePrice_CommonStoreFormats_AreReadAsThePrice(string text, string locale, double expected) =>
        PriceParser.Parse(text, locale)!.Value.Amount.Should().Be(Dec(expected));

    [Theory]
    // Joining the digits gave 3525. Which of the two is the price is unknown, so neither is.
    [InlineData("$35 $25")]
    [InlineData("$35.00 $25.00")]
    [InlineData("$10 - $20")]
    [InlineData("Was $35.00 now $25.00")]
    public void ParsePrice_SeveralAmounts_ReturnsNull(string text) =>
        PriceParser.Parse(text, "en-US").Should().BeNull();

    [Fact]
    public void ParsePrice_TheSameAmountTwice_ReturnsIt() =>
        // Amazon's .a-price holds the price for screen readers and again for the eye.
        PriceParser.Parse("$1,299.99$1,299.99", "en-US")!.Value.Amount.Should().Be(1299.99m);

    [Theory]
    // No shop prices to a tenth of a cent, so in a currency that groups with dots three digits are thousands.
    [InlineData("1.299 \u20AC", null, 1299)]
    [InlineData("Rp 299.000", "IDR", 299000)]
    [InlineData("1.299", "DKK", 1299)]
    [InlineData("1.299.000 \u20AB", null, 1299000)]
    [InlineData("1.299.000", null, 1299000)]
    [InlineData("0.299 \u20AC", null, 0.30)]
    public void ParsePrice_DotWithThreeDigitsInADotGroupingCurrency_ReadsThousands(
        string priceText, string? siteCurrency, double expected) =>
        PriceParser.Parse(priceText, "en-US", siteCurrency)!.Value.Amount.Should().Be(Dec(expected));

    [Theory]
    // A price that a shop computed (net plus tax) has more than two decimals, whatever the locale.
    [InlineData("82.6446", "de-DE", 82.64)]
    [InlineData("49.9900", "pt-PT", 49.99)]
    [InlineData("82,6446", "en-US", 82.64)]
    [InlineData("10.005", "en-US", 10.01)]
    public void ParsePrice_MoreThanTwoDecimals_RoundsToWhatTheColumnKeeps(
        string priceText, string locale, double expected) =>
        PriceParser.Parse(priceText, locale)!.Value.Amount.Should().Be(Dec(expected));

    [Fact]
    public void ParsePrice_RoundsToZero_ReturnsNull() =>
        PriceParser.Parse("0.0049").Should().BeNull();

    [Theory]
    [InlineData("20% OFF")]
    [InlineData("Save 20 %")]
    public void ParsePrice_Percentage_ReturnsNull(string priceText) =>
        PriceParser.Parse(priceText).Should().BeNull();

    [Theory]
    [InlineData("49.95.-", 49.95)]
    [InlineData("$1,299.50. - free shipping", 1299.50)]
    public void ParsePrice_DashAfterCents_KeepsTheCents(string priceText, double expected) =>
        PriceParser.Parse(priceText)!.Value.Amount.Should().Be(Dec(expected));

    [Theory]
    [InlineData("en-US", 499)]
    [InlineData("de-DE", 499000)]
    public void ParsePrice_ThreeDecimalsFromJsonLd_OnlyTheStoreLocaleReadsThousands(string locale, double expected) =>
        PriceParser.Parse("499.000", locale, "EUR", fromJsonLd: true)!.Value.Amount.Should().Be(Dec(expected));

    [Fact]
    public void Parse_MinusFollowedByManySpaces_IsNotQuadratic()
    {
        var text = "-" + new string(' ', 200_000) + "x";
        var clock = System.Diagnostics.Stopwatch.StartNew();

        PriceParser.Parse(text).Should().BeNull();

        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5), "the quadratic pattern took minutes");
    }

    [Fact]
    public void Parse_NumberTheColumnCannotHold_ReturnsNull() =>
        PriceParser.Parse("$12345678901234567890").Should().BeNull();
}
