using System.Text;
using System.Text.RegularExpressions;
using AngleSharp;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace Ophi.Infrastructure.Scraping;

/// <summary>
/// Picks the encoding of a fetched page: the Content-Type charset, then a <c>meta</c> declaration in the
/// first 1024 bytes, then UTF-8. A byte-order mark outranks all of these; the reader handles it.
/// </summary>
internal static partial class HtmlCharset
{
    private const int MetaScanBytes = 1024;

    /// <summary>
    /// Unclosed formatting tags make the standard's algorithm copy them into every later paragraph, so 60 KB
    /// of hostile HTML becomes gigabytes of elements. A real 10 MB page parses in about two seconds.
    /// </summary>
    internal static readonly TimeSpan ParseTimeout = TimeSpan.FromSeconds(5);

    // windows-125x, Shift_JIS and the other legacy code pages are not available without this
    static HtmlCharset() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static Encoding Detect(string? headerCharset, ReadOnlySpan<byte> body)
    {
        if (FromName(headerCharset) is { } fromHeader)
            return fromHeader;

        var head = Encoding.Latin1.GetString(body[..Math.Min(body.Length, MetaScanBytes)]);
        var meta = MetaCharset().Match(head);
        var fromMeta = meta.Success ? FromName(meta.Groups[1].Value) : null;

        // A UTF-16 declaration that could be read as ASCII is wrong (the HTML standard reads it as UTF-8)
        return fromMeta is null || fromMeta.CodePage is 1200 or 1201 ? Encoding.UTF8 : fromMeta;
    }

    /// <summary>
    /// Parses HTML that is already decoded. <c>OpenAsync(req =&gt; req.Content(html))</c> re-encodes the
    /// string and then obeys its <c>meta charset</c>, which garbles a page that declares a legacy one.
    /// </summary>
    /// <exception cref="TimeoutException">The page took longer than <see cref="ParseTimeout"/>.</exception>
    public static async Task<IDocument> ParseAsync(IBrowsingContext context, string html, CancellationToken cancellationToken)
    {
        using var limited = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limited.CancelAfter(ParseTimeout);
        try
        {
            return await new HtmlParser(new HtmlParserOptions(), context).ParseDocumentAsync(html, limited.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The page took too long to parse.");
        }
    }

    private static Encoding? FromName(string? name)
    {
        name = name?.Trim().Trim('"', '\'').Trim();
        if (string.IsNullOrEmpty(name))
            return null;

        try
        {
            var encoding = Encoding.GetEncoding(name);
            // The HTML standard reads the Latin-1 and ASCII labels as windows-1252 (and Latin-5 as
            // windows-1254), which has the curly quotes and the euro sign.
            return encoding.CodePage switch
            {
                28591 or 20127 => Encoding.GetEncoding(1252),
                28599 => Encoding.GetEncoding(1254),
                _ => encoding
            };
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    // Matches both <meta charset=x> and the http-equiv form, whose charset sits inside content="..."
    [GeneratedRegex("""<meta\s[^>]*?charset\s*=\s*["']?\s*([A-Za-z0-9_.:\-]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex MetaCharset();
}
