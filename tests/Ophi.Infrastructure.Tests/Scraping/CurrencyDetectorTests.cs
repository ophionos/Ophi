using FluentAssertions;
using Ophi.Infrastructure.Scraping;

namespace Ophi.Infrastructure.Tests.Scraping;

public class CurrencyDetectorTests
{
    [Theory]
    [InlineData("₹4,999", null, "INR")]
    [InlineData("Rs. 499", null, "INR")]
    [InlineData("Rs. 499", "PKR", "PKR")]
    [InlineData("299,00 zł", null, "PLN")]
    [InlineData("1 299 Kč", null, "CZK")]
    [InlineData("CHF 49.90", null, "CHF")]
    [InlineData("EUR25,00", null, "EUR")]
    [InlineData("499 kr", "NOK", "NOK")]
    [InlineData("499 kr.", "DKK", "DKK")]
    [InlineData("499 kr", null, "SEK")]
    [InlineData("$25.00", null, "USD")]
    [InlineData("$25.00", "CAD", "CAD")]
    [InlineData("$25.00", "EUR", "USD")]
    [InlineData("US$25.00", "CAD", "USD")]
    [InlineData("CA$25.00", null, "CAD")]
    [InlineData("R$ 25,00", null, "BRL")]
    [InlineData("¥1000", null, "JPY")]
    [InlineData("¥1000", "CNY", "CNY")]
    [InlineData("25.00", null, "USD")]
    [InlineData("25.00", "PLN", "PLN")]
    [InlineData("Christmas offer 25.00", null, "USD")]
    public void Detect_ReturnsTheCurrencyOfTheText(string text, string? siteCurrency, string expected) =>
        CurrencyDetector.Detect(text, siteCurrency).Should().Be(expected);

    [Theory]
    [InlineData("https://www.amazon.ca/dp/1", "CAD")]
    [InlineData("https://www.amazon.com.au/dp/1", "AUD")]
    [InlineData("https://www.amazon.in/dp/1", "INR")]
    [InlineData("https://www.amazon.se/dp/1", "SEK")]
    [InlineData("https://www.amazon.pl/dp/1", "PLN")]
    [InlineData("https://www.amazon.de/dp/1", "EUR")]
    [InlineData("https://www.amazon.com/dp/1", null)]
    [InlineData("https://shop.example.io/1", null)]
    public void ForSite_ReadsTheCountryDomain(string url, string? expected) =>
        CurrencyDetector.ForSite(url).Should().Be(expected);
}
