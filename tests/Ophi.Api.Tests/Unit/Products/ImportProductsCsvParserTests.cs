using System.Text;
using FluentAssertions;
using Ophi.Api.Features.Products;

namespace Ophi.Api.Tests.Unit.Products;

public class ImportProductsCsvParserTests
{
    private static Stream ToStream(string csv) => new MemoryStream(Encoding.UTF8.GetBytes(csv));

    [Fact]
    public async Task ParseCsvAsync_SimpleRow_ReturnsFields()
    {
        var rows = await ImportProducts.ParseCsvAsync(
            ToStream("url,name,target_price\nhttps://amazon.com/dp/A,Widget,9.99"),
            CancellationToken.None);

        rows.Should().HaveCount(1);
        rows[0].Url.Should().Be("https://amazon.com/dp/A");
        rows[0].Name.Should().Be("Widget");
        rows[0].TargetPrice.Should().Be(9.99m);
        rows[0].LineNumber.Should().Be(2);
    }

    [Fact]
    public async Task ParseCsvAsync_QuotedFieldWithComma_PreservesComma()
    {
        var rows = await ImportProducts.ParseCsvAsync(
            ToStream("url,name\nhttps://example.com/x,\"Hello, World\""),
            CancellationToken.None);

        rows.Should().HaveCount(1);
        rows[0].Name.Should().Be("Hello, World");
    }

    [Fact]
    public async Task ParseCsvAsync_QuotedFieldWithEscapedQuote_Preserves()
    {
        var rows = await ImportProducts.ParseCsvAsync(
            ToStream("url,name\nhttps://example.com/y,\"say \"\"hi\"\"\""),
            CancellationToken.None);

        rows.Should().HaveCount(1);
        rows[0].Name.Should().Be("say \"hi\"");
    }

    [Fact]
    public async Task ParseCsvAsync_MissingOptionalColumns_ReturnsNulls()
    {
        var rows = await ImportProducts.ParseCsvAsync(
            ToStream("url\nhttps://example.com/z"),
            CancellationToken.None);

        rows.Should().HaveCount(1);
        rows[0].Name.Should().BeNull();
        rows[0].TargetPrice.Should().BeNull();
        rows[0].Tags.Should().BeNull();
    }

    [Fact]
    public async Task ParseCsvAsync_HeaderIsCaseInsensitive()
    {
        var rows = await ImportProducts.ParseCsvAsync(
            ToStream("URL,Name,Target_Price\nhttps://example.com/a,Widget,5.00"),
            CancellationToken.None);

        rows.Should().HaveCount(1);
        rows[0].Url.Should().Be("https://example.com/a");
        rows[0].Name.Should().Be("Widget");
        rows[0].TargetPrice.Should().Be(5.00m);
    }

    [Fact]
    public async Task ParseCsvAsync_EmptyStream_Throws()
    {
        var act = async () => await ImportProducts.ParseCsvAsync(ToStream(""), CancellationToken.None);

        await act.Should().ThrowAsync<Exception>()
            .Where(e => e.Message.Contains("empty", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ParseCsvAsync_HeaderWithoutUrlColumn_Throws()
    {
        var act = async () => await ImportProducts.ParseCsvAsync(
            ToStream("name,price\nWidget,10"),
            CancellationToken.None);

        await act.Should().ThrowAsync<Exception>()
            .Where(e => e.Message.Contains("url", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ParseCsvAsync_InvalidTargetPrice_ReturnsNull()
    {
        var rows = await ImportProducts.ParseCsvAsync(
            ToStream("url,target_price\nhttps://example.com/b,not-a-number"),
            CancellationToken.None);

        rows.Should().HaveCount(1);
        rows[0].TargetPrice.Should().BeNull();
    }

    [Fact]
    public async Task ParseCsvAsync_MultipleRows_AllReturned()
    {
        var csv = """
            url,name
            https://example.com/1,Item One
            https://example.com/2,Item Two
            https://example.com/3,Item Three
            """;
        var rows = await ImportProducts.ParseCsvAsync(ToStream(csv), CancellationToken.None);

        rows.Should().HaveCount(3);
        rows.Select(r => r.Name).Should().Equal("Item One", "Item Two", "Item Three");
        rows.Select(r => r.LineNumber).Should().Equal(2, 3, 4);
    }

    [Fact]
    public async Task ParseCsvAsync_TagsField_Preserved()
    {
        var rows = await ImportProducts.ParseCsvAsync(
            ToStream("url,tags\nhttps://example.com/c,\"electronics, books\""),
            CancellationToken.None);

        rows.Should().HaveCount(1);
        rows[0].Tags.Should().Be("electronics, books");
    }
    [Fact]
    public async Task ParseCsvAsync_TargetPriceWithThousandsSeparator_IsInvalidNotMisread()
    {
        var rows = await ImportProducts.ParseCsvAsync(
            ToStream("url,target_price\nhttps://example.com/b,\"49,99\""),
            CancellationToken.None);

        rows[0].TargetPrice.Should().BeNull();
        rows[0].InvalidTargetPrice.Should().Be("49,99");
    }

    [Fact]
    public async Task ParseCsvAsync_CurrencyColumn_IsRead()
    {
        var rows = await ImportProducts.ParseCsvAsync(
            ToStream("url,currency\nhttps://example.com/b,eur"),
            CancellationToken.None);

        rows[0].Currency.Should().Be("eur");
    }

    [Theory]
    [InlineData("'=SUM(A1)", "=SUM(A1)")]
    [InlineData("'+1", "+1")]
    [InlineData("'-1", "-1")]
    [InlineData("'@x", "@x")]
    [InlineData("'\tx", "\tx")]
    [InlineData("''=x", "''=x")]
    [InlineData("'Quoted'", "'Quoted'")]
    public async Task ParseCsvAsync_NeutralisedText_LosesExactlyTheAddedQuote(string cell, string expected)
    {
        var rows = await ImportProducts.ParseCsvAsync(
            ToStream($"url,name,tags\nhttps://example.com/b,\"{cell}\",\"{cell}\""),
            CancellationToken.None);

        rows[0].Name.Should().Be(expected);
        rows[0].Tags.Should().Be(expected);
    }

    [Theory]
    [InlineData("url,name\nhttps://a.test/1,\"oops\nhttps://a.test/2,b\n", 2)]
    [InlineData("url,name\nhttps://a.test/1,a\nhttps://a.test/2,\"oops\nhttps://a.test/3,\"c\"\n", 3)]
    public async Task ParseCsvAsync_UnclosedQuote_ThrowsNamingTheLine(string csv, int line)
    {
        var act = () => ImportProducts.ParseCsvAsync(ToStream(csv), CancellationToken.None);

        (await act.Should().ThrowAsync<Exception>()).WithMessage($"*line {line}*");
    }

    [Theory]
    [InlineData("url,name\nhttps://a.test/1,12\" screen\n")]
    [InlineData("url,name\nhttps://a.test/1, \"two\nlines\" \n")]
    public async Task ParseCsvAsync_QuotesThatAreFine_AreAccepted(string csv)
    {
        var rows = await ImportProducts.ParseCsvAsync(ToStream(csv), CancellationToken.None);

        rows.Should().HaveCount(1);
    }

    [Fact]
    public async Task ParseCsvAsync_SemicolonHeader_SplitsOnSemicolons()
    {
        var rows = await ImportProducts.ParseCsvAsync(
            ToStream("url;name;tags\nhttps://a.test/1;Widget, big;x,y\n"), CancellationToken.None);

        rows[0].Name.Should().Be("Widget, big");
        rows[0].Tags.Should().Be("x,y");
    }

    [Fact]
    public async Task ParseCsvAsync_NotUtf8_ReadsWindows1252()
    {
        byte[] bytes = [.. "url,name\nhttps://a.test/1,Caf"u8, 0xE9, 0x20, 0x80];

        var rows = await ImportProducts.ParseCsvAsync(new MemoryStream(bytes), CancellationToken.None);

        rows[0].Name.Should().Be("Caf\u00e9 \u20ac");
    }
}
