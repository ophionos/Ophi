using System.Text;
using FluentAssertions;
using Ophi.Infrastructure.Scraping;

namespace Ophi.Infrastructure.Tests.Scraping;

public class HtmlCharsetTests
{
    [Theory]
    [InlineData("iso-8859-1")]
    [InlineData("latin1")]
    [InlineData("us-ascii")]
    [InlineData("windows-1252")]
    public void Detect_LatinLabel_DecodesTheWindowsQuotesThatBrowsersShow(string label)
    {
        byte[] body = [0x93, 0x48, 0x69, 0x94, 0x20, 0x80];

        HtmlCharset.Detect(label, body).GetString(body).Should().Be("\u201cHi\u201d \u20ac");
        HtmlCharset.Detect(null, Encoding.ASCII.GetBytes($"<meta charset={label}>")).GetString(body)
            .Should().Be("\u201cHi\u201d \u20ac");
    }

    [Fact]
    public void Detect_Utf8_StaysUtf8() => HtmlCharset.Detect("utf-8", []).Should().Be(Encoding.UTF8);
}
