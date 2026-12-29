using System.Net;

namespace Ophi.Infrastructure.Net;

/// <summary>
/// Follows redirects for the page scraper with a cookie jar per page load. The primary handler is shared by
/// every user's scrapes, so its own jar would give one user the region or currency cookie another user's
/// scrape was set. Without any jar, a shop that sets a cookie and redirects to itself never arrives.
/// </summary>
internal sealed class PageRedirectHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    private const int MaxRedirects = 20;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var cookies = new CookieContainer();
        var current = request;

        for (var redirects = 0; ; redirects++)
        {
            var uri = current.RequestUri!;
            if (cookies.GetCookieHeader(uri) is { Length: > 0 } header)
                current.Headers.TryAddWithoutValidation("Cookie", header);

            var response = await base.SendAsync(current, cancellationToken);
            StoreCookies(cookies, uri, response);

            if (redirects == MaxRedirects || RedirectTarget.Of(uri, response) is not { } target)
                return response;

            response.Dispose();
            current = new HttpRequestMessage(request.Method, target) { Version = request.Version, VersionPolicy = request.VersionPolicy };
            foreach (var (name, values) in request.Headers.Where(h => h.Key != "Cookie"))
                current.Headers.TryAddWithoutValidation(name, values);
        }
    }

    private static void StoreCookies(CookieContainer cookies, Uri uri, HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var values))
            return;

        foreach (var value in values)
        {
            try { cookies.SetCookies(uri, value); }
            catch (CookieException) { /* a malformed or foreign cookie is ignored, as a browser does */ }
        }
    }
}
