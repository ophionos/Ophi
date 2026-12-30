using FluentAssertions;
using Ophi.Infrastructure.Scraping;

namespace Ophi.Infrastructure.Tests.Scraping;

public class JsonPathExtractorTests
{
    [Fact]
    public void Extract_WithSimplePricePath_ReturnsPrice()
    {
        var jsonLd = """{"@type":"Product","name":"Widget","offers":{"price":"29.99"}}""";

        var result = JsonPathExtractor.Extract([jsonLd], "$.offers.price");

        result.Should().Be("29.99");
    }

    [Fact]
    public void Extract_WithOffersArray_ReturnsFirstPrice()
    {
        var jsonLd = """{"@type":"Product","offers":[{"price":"19.99"},{"price":"24.99"}]}""";

        var result = JsonPathExtractor.Extract([jsonLd], "$.offers[0].price");

        result.Should().Be("19.99");
    }

    [Fact]
    public void Extract_WithLowPrice_ReturnsLowPrice()
    {
        var jsonLd = """{"@type":"Product","offers":{"lowPrice":"14.99","highPrice":"29.99"}}""";

        var result = JsonPathExtractor.Extract([jsonLd], "$.offers.lowPrice");

        result.Should().Be("14.99");
    }

    [Fact]
    public void Extract_WithNamePath_ReturnsName()
    {
        var jsonLd = """{"@type":"Product","name":"Sony WH-1000XM5"}""";

        var result = JsonPathExtractor.Extract([jsonLd], "$.name");

        result.Should().Be("Sony WH-1000XM5");
    }

    [Fact]
    public void Extract_WithImagePath_ReturnsImageUrl()
    {
        var jsonLd = """{"@type":"Product","image":"https://example.com/product.jpg"}""";

        var result = JsonPathExtractor.Extract([jsonLd], "$.image");

        result.Should().Be("https://example.com/product.jpg");
    }

    [Fact]
    public void Extract_WithImageArray_ReturnsFirstImage()
    {
        var jsonLd = """{"@type":"Product","image":["https://example.com/1.jpg","https://example.com/2.jpg"]}""";

        var result = JsonPathExtractor.Extract([jsonLd], "$.image[0]");

        result.Should().Be("https://example.com/1.jpg");
    }

    [Fact]
    public void Extract_WithNoMatchingPath_ReturnsNull()
    {
        var jsonLd = """{"@type":"Product","name":"Widget"}""";

        var result = JsonPathExtractor.Extract([jsonLd], "$.offers.price");

        result.Should().BeNull();
    }

    [Fact]
    public void Extract_WithInvalidJsonPath_ReturnsNull()
    {
        var jsonLd = """{"@type":"Product","name":"Widget"}""";

        var result = JsonPathExtractor.Extract([jsonLd], "[[[invalid");

        result.Should().BeNull();
    }

    [Fact]
    public void Extract_WithMalformedJson_ReturnsNull()
    {
        var jsonLd = "not valid json at all {{{";

        var result = JsonPathExtractor.Extract([jsonLd], "$.name");

        result.Should().BeNull();
    }

    [Fact]
    public void Extract_WithEmptyJsonLdList_ReturnsNull()
    {
        var result = JsonPathExtractor.Extract([], "$.name");

        result.Should().BeNull();
    }

    [Fact]
    public void Extract_WithMultipleJsonLdBlocks_SearchesAll()
    {
        var block1 = """{"@type":"BreadcrumbList","itemListElement":[]}""";
        var block2 = """{"@type":"Product","name":"Widget","offers":{"price":"42.00"}}""";

        var result = JsonPathExtractor.Extract([block1, block2], "$.offers.price");

        result.Should().Be("42.00");
    }

    [Fact]
    public void Extract_WithGraphArray_NavigatesCorrectly()
    {
        var jsonLd = """{"@graph":[{"@type":"WebPage"},{"@type":"Product","name":"Widget","offers":{"price":"15.00"}}]}""";

        var result = JsonPathExtractor.Extract([jsonLd], "$['@graph'][1].offers.price");

        result.Should().Be("15.00");
    }

    [Fact]
    public void Extract_WithNumericPrice_ReturnsStringValue()
    {
        var jsonLd = """{"@type":"Product","offers":{"price":29.99}}""";

        var result = JsonPathExtractor.Extract([jsonLd], "$.offers.price");

        result.Should().Be("29.99");
    }

    [Fact]
    public void Extract_WithNullValue_ReturnsNull()
    {
        var jsonLd = """{"@type":"Product","offers":{"price":null}}""";

        var result = JsonPathExtractor.Extract([jsonLd], "$.offers.price");

        result.Should().BeNull();
    }

    [Fact]
    public void Extract_WithRootArray_NavigatesCorrectly()
    {
        var jsonLd = """[{"@type":"Product","offers":{"price":"10.00"}},{"@type":"Product","offers":{"price":"20.00"}}]""";

        var result = JsonPathExtractor.Extract([jsonLd], "$[0].offers.price");

        result.Should().Be("10.00");
    }

    [Fact]
    public void ExtractAll_WithMultiplePaths_ReturnsFirstMatch()
    {
        var jsonLd = """{"@type":"Product","offers":{"lowPrice":"14.99"}}""";

        var result = JsonPathExtractor.ExtractFirst(
            [jsonLd],
            ["$.offers.price", "$.offers.lowPrice", "$.offers[0].price"]);

        result.Should().Be("14.99");
    }

    [Fact]
    public void ExtractFirst_WithNoPaths_ReturnsNull()
    {
        var jsonLd = """{"@type":"Product","name":"Widget"}""";

        var result = JsonPathExtractor.ExtractFirst([jsonLd], []);

        result.Should().BeNull();
    }

    [Fact]
    public void ExtractAvailability_WithOutOfStockOffer_YieldsValue()
    {
        var jsonLd = """{"@type":"Product","offers":{"availability":"https://schema.org/OutOfStock"}}""";

        var result = JsonPathExtractor.ExtractAvailability([jsonLd]).ToList();

        result.Should().ContainSingle().Which.Should().Be("https://schema.org/OutOfStock");
    }

    [Fact]
    public void ExtractAvailability_WithOffersArray_FindsNestedValue()
    {
        var jsonLd = """{"@type":"Product","offers":[{"availability":"https://schema.org/InStock"}]}""";

        var result = JsonPathExtractor.ExtractAvailability([jsonLd]).ToList();

        result.Should().ContainSingle().Which.Should().Be("https://schema.org/InStock");
    }

    [Fact]
    public void ExtractAvailability_WithNoAvailabilityField_YieldsEmpty()
    {
        var jsonLd = """{"@type":"Product","offers":{"price":"19.99"}}""";

        var result = JsonPathExtractor.ExtractAvailability([jsonLd]).ToList();

        result.Should().BeEmpty();
    }

    [Fact]
    public void ExtractAvailability_WithMultipleBlocks_YieldsAllValuesAcrossBlocks()
    {
        // Regression test for multi-block JSON-LD: an OOS value in any block must surface,
        // even if an earlier block has an InStock value. Matches the regex-era semantics that
        // checked every script tag rather than stopping at the first match.
        var inStockBlock = """{"@type":"Product","offers":{"availability":"https://schema.org/InStock"}}""";
        var oosBlock = """{"@type":"Product","offers":{"availability":"https://schema.org/OutOfStock"}}""";

        var result = JsonPathExtractor.ExtractAvailability([inStockBlock, oosBlock]).ToList();

        result.Should().HaveCount(2);
        result.Should().Contain("https://schema.org/OutOfStock");
    }

    [Fact]
    public void ExtractCurrencyCode_WithThreeLetterCode_ReturnsUppercased()
    {
        var jsonLd = """{"@type":"Product","offers":{"priceCurrency":"eur"}}""";

        var result = JsonPathExtractor.ExtractCurrencyCode([jsonLd]);

        result.Should().Be("EUR");
    }

    [Fact]
    public void ExtractCurrencyCode_WithOffersArray_FindsCurrency()
    {
        var jsonLd = """{"@type":"Product","offers":[{"priceCurrency":"USD","price":"19.99"}]}""";

        var result = JsonPathExtractor.ExtractCurrencyCode([jsonLd]);

        result.Should().Be("USD");
    }

    [Fact]
    public void ExtractCurrencyCode_WithInvalidLengthCode_ReturnsNull()
    {
        var jsonLd = """{"@type":"Product","offers":{"priceCurrency":"DOLLAR"}}""";

        var result = JsonPathExtractor.ExtractCurrencyCode([jsonLd]);

        result.Should().BeNull();
    }

    [Fact]
    public void ExtractCurrencyCode_WithMissingField_ReturnsNull()
    {
        var jsonLd = """{"@type":"Product","name":"Widget"}""";

        var result = JsonPathExtractor.ExtractCurrencyCode([jsonLd]);

        result.Should().BeNull();
    }

    [Fact]
    public void ExtractCurrencyCode_WithInvalidThenValidAcrossBlocks_ReturnsValid()
    {
        // Regression test: a non-3-letter value in block 1 must not mask a valid code in block 2.
        var garbageBlock = """{"@type":"Product","offers":{"priceCurrency":"DOLLAR"}}""";
        var validBlock = """{"@type":"Product","offers":{"priceCurrency":"USD"}}""";

        var result = JsonPathExtractor.ExtractCurrencyCode([garbageBlock, validBlock]);

        result.Should().Be("USD");
    }

    [Fact]
    public void ExtractAll_WithMultipleMatches_YieldsAll()
    {
        var jsonLd = """{"@type":"Product","offers":[{"price":"1"},{"price":"2"},{"price":"3"}]}""";

        var result = JsonPathExtractor.ExtractAll([jsonLd], "$..price").ToList();

        result.Should().Equal("1", "2", "3");
    }

    #region Non-scalar matches

    [Fact]
    public void Extract_WithArrayValue_ReturnsNull()
    {
        // "[10,20]" stringified and handed to PriceParser loses its brackets, leaving "10,20",
        // which the European-comma heuristic reads as the decimal 10.20 — a fabricated price that
        // is neither bound. A price is always scalar; a structural node means "no match here".
        var jsonLd = """{"@type":"Product","offers":{"price":[10,20]}}""";

        var result = JsonPathExtractor.Extract([jsonLd], "$..price");

        result.Should().BeNull();
    }

    [Fact]
    public void Extract_WithObjectValue_ReturnsNull()
    {
        var jsonLd = """{"@type":"Product","offers":{"price":{"value":10,"currency":"EUR"}}}""";

        var result = JsonPathExtractor.Extract([jsonLd], "$..price");

        result.Should().BeNull();
    }

    [Fact]
    public void Extract_SkipsNonScalarMatch_AndReturnsLaterScalarInSameBlock()
    {
        // Extract previously inspected only Matches[0] and gave up on the whole block, so a
        // structural first match masked a perfectly good scalar alongside it.
        var jsonLd = """{"a":{"price":[1,2]},"b":{"price":9.99}}""";

        var result = JsonPathExtractor.Extract([jsonLd], "$..price");

        result.Should().Be("9.99");
    }

    [Fact]
    public void ExtractAll_OmitsNonScalarMatches()
    {
        var jsonLd = """{"a":{"price":[1,2]},"b":{"price":"5.50"},"c":{"price":{"v":1}}}""";

        var result = JsonPathExtractor.ExtractAll([jsonLd], "$..price").ToList();

        result.Should().Equal("5.50");
    }

    #endregion

    [Theory]
    // One variant left: in stock.
    [InlineData("""{"@type":"Product","offers":[{"price":"10","availability":"https://schema.org/OutOfStock"},{"price":"12","availability":"https://schema.org/InStock"}]}""", false)]
    [InlineData("""{"@type":"ProductGroup","hasVariant":[{"@type":"Product","offers":{"price":"10","availability":"OutOfStock"}},{"@type":"Product","offers":{"price":"12","availability":"InStock"}}]}""", false)]
    [InlineData("""{"@type":"Product","offers":{"@type":"AggregateOffer","lowPrice":"10","offers":[{"availability":"SoldOut"},{"availability":"InStock"}]}}""", false)]
    [InlineData("""{"@type":"Product","offers":[{"availability":"OutOfStock"},{"availability":"SoldOut"}]}""", true)]
    // An available related product says nothing about this one, whether it comes before or after.
    [InlineData("""[{"@type":"ItemList","itemListElement":[{"item":{"@type":"Product","offers":{"availability":"InStock"}}}]},{"@type":"Product","offers":{"availability":"OutOfStock"}}]""", true)]
    [InlineData("""[{"@type":"Product","offers":{"availability":"OutOfStock"}},{"@type":"Product","offers":{"availability":"InStock"}}]""", true)]
    [InlineData("""[{"@type":"Product","offers":{"availability":"InStock"},"isRelatedTo":{"@type":"Product","offers":{"availability":"OutOfStock"}}}]""", false)]
    [InlineData("""{"offers":{"availability":"OutOfStock"}}""", true)]
    [InlineData("""{"@type":"Product","offers":{"price":"10"}}""", false)]
    public void IsOutOfStock_JudgesTheProductsOwnOffers(string jsonLd, bool expected) =>
        JsonPathExtractor.IsOutOfStock([jsonLd]).Should().Be(expected);

    [Fact]
    public void ExtractProductOfferPrices_SoldOutVariantFirst_YieldsTheBuyablePriceFirst()
    {
        const string jsonLd = """{"@type":"Product","offers":[{"price":"10","availability":"OutOfStock"},{"price":"12","availability":"InStock"}]}""";

        JsonPathExtractor.ExtractProductOfferPrices([jsonLd]).Select(o => o.Price).Should().Equal("12", "10");
    }

    [Theory]
    // The offer the tracked address selects, not the first one.
    [InlineData("""{"@type":"Product","offers":[{"price":"100","url":"https://s.example/p?variant=111"},{"price":"200","url":"https://s.example/p?variant=222"}]}""", "200")]
    [InlineData("""{"@type":"Product","offers":[{"price":"100","url":"/p?variant=111"},{"price":"200","url":"/p?variant=222"}]}""", "200")]
    // Offers that all name the page itself say nothing about the variant.
    [InlineData("""{"@type":"Product","offers":[{"price":"100","url":"https://s.example/p"},{"price":"200","url":"https://s.example/p"}]}""", "100")]
    // A related product in a list comes after the page's own product.
    [InlineData("""[{"@type":"ItemList","itemListElement":[{"item":{"@type":"Product","offers":{"price":"3.99"}}}]},{"@type":"Product","offers":{"price":"25.99"}}]""", "25.99")]
    [InlineData("""{"@type":"ItemList","itemListElement":[{"item":{"@type":"Product","offers":{"price":"3.99"}}}]}""", "3.99")]
    // The struck-through price is what it used to cost.
    [InlineData("""{"@type":"Product","offers":{"priceSpecification":[{"priceType":"https://schema.org/StrikethroughPrice","price":"45"},{"price":"35"}]}}""", "35")]
    [InlineData("""{"@type":"Product","offers":{"priceSpecification":{"priceType":"https://schema.org/ListPrice","price":"45"}}}""", null)]
    // A JSON number has a decimal point by definition; it must not reach the locale rules.
    [InlineData("""{"@type":"Product","offers":{"price":1.299}}""", "1.30")]
    [InlineData("""{"@type":"Product","offers":{"price":499.000}}""", "499.00")]
    [InlineData("""{"@type":"Product","offers":{"price":499}}""", "499")]
    public void ExtractProductOfferPrices_YieldsTheTrackedOfferFirst(string jsonLd, string? expected) =>
        JsonPathExtractor.ExtractProductOfferPrices([jsonLd], "https://s.example/p?variant=222")
            .Select(o => o.Price).FirstOrDefault().Should().Be(expected);

    [Fact]
    public void ExtractProductOfferPrices_OffersInTwoCurrencies_KeepsEachWithItsPrice()
    {
        const string jsonLd = """{"@type":"Product","offers":[{"price":"99","priceCurrency":"USD","availability":"SoldOut"},{"price":"90","priceCurrency":"EUR","availability":"InStock"}]}""";

        JsonPathExtractor.ExtractProductOfferPrices([jsonLd]).First().Should().Be(new JsonPathExtractor.OfferPrice("90", "EUR"));
    }

    [Fact]
    public void ExtractCurrencyCode_SymbolOfThreeCharacters_IsNotACode() =>
        JsonPathExtractor.ExtractCurrencyCode(["""[{"priceCurrency":"Rs."},{"priceCurrency":"inr"}]"""]).Should().Be("INR");
}
