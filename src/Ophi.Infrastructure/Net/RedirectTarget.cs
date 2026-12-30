namespace Ophi.Infrastructure.Net;

internal static class RedirectTarget
{
    /// <summary>
    /// Where <paramref name="response"/> redirects, or null when it does not, or not to a usable place. A
    /// step from https to http is refused, as the framework's own redirect handling does.
    /// </summary>
    public static Uri? Of(Uri requested, HttpResponseMessage response)
    {
        if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)
            || response.Headers.Location is not { } location
            || !Uri.TryCreate(requested, location, out var target))
            return null;

        return target.Scheme == Uri.UriSchemeHttps
            || (target.Scheme == Uri.UriSchemeHttp && requested.Scheme == Uri.UriSchemeHttp)
            ? target : null;
    }
}
