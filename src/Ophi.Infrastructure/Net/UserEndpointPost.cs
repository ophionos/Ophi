using System.Net;

namespace Ophi.Infrastructure.Net;

/// <summary>POSTs to an endpoint a user chose (webhook, ntfy).</summary>
internal static class UserEndpointPost
{
    private const int MaxRedirects = 5;

    /// <summary>
    /// Posts and throws <see cref="HttpRequestException"/> (with the status) unless the endpoint took it. The
    /// response body is never read: the endpoint may send any amount. The client must not follow redirects
    /// itself: it would turn the POST into a GET without a body, and report the page it lands on as delivered.
    /// </summary>
    public static async Task PostToUserEndpointAsync(
        this HttpClient client, Uri uri, Func<HttpContent> createContent, CancellationToken cancellationToken)
    {
        for (var redirects = 0; ; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = createContent() };
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

            if (response.IsSuccessStatusCode)
                return;

            var target = RedirectTarget.Of(uri, response);
            if (target is not null && redirects < MaxRedirects && WantsThePostAgain(uri, target, response.StatusCode))
            {
                uri = target;
                continue;
            }

            // 302/303 elsewhere: the endpoint took the POST and points to a page about it (Google Apps Script).
            if (target is not null && response.StatusCode is HttpStatusCode.Found or HttpStatusCode.SeeOther)
                return;

            throw new HttpRequestException($"The endpoint returned HTTP {(int)response.StatusCode}", null, response.StatusCode);
        }
    }

    private static bool WantsThePostAgain(Uri from, Uri to, HttpStatusCode status) =>
        status is HttpStatusCode.MovedPermanently or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect
        || (status is HttpStatusCode.Found && from.Scheme != to.Scheme && from.Host == to.Host);
}
