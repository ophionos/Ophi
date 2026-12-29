using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;

namespace Ophi.Infrastructure.Net;

/// <summary>
/// The primary handler for every HTTP client that fetches a user-chosen URL. It resolves the host
/// itself, drops every address <see cref="AddressPolicy"/> blocks, and connects to an address it checked
/// — so the check and the connection use the same address (no DNS-rebinding window). Each new connection
/// goes through the same callback, so every redirect hop is checked. TLS still uses the request host for SNI and certificate validation.
/// </summary>
public static class PublicAddressHandler
{
    /// <summary>Fixed text: it must never carry the resolved address, which would reveal internal DNS.</summary>
    public const string BlockedMessage = "The destination resolves to a private or reserved network address.";

    public static HttpMessageHandler Create(
        Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null,
        Func<IPAddress, bool>? isBlocked = null,
        UpstreamProxy? upstream = null,
        DecompressionMethods decompression = DecompressionMethods.None)
    {
        resolve ??= Dns.GetHostAddressesAsync;
        isBlocked ??= AddressPolicy.IsBlocked;

        return new SocketsHttpHandler
        {
            // With a system proxy the callback would connect to (and check) the proxy, not the target.
            // An UpstreamProxy is different: the callback checks the target, then tunnels to that address.
            UseProxy = false,
            // One handler serves every user, so it keeps no cookies, and its callers follow redirects
            // (PageRedirectHandler, UserEndpointPost).
            UseCookies = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = decompression,
            ConnectCallback = async (context, cancellationToken) =>
                new NetworkStream(
                    await PinnedConnector.ConnectAsync(
                        context.DnsEndPoint.Host, context.DnsEndPoint.Port, resolve, isBlocked, cancellationToken,
                        upstream),
                    ownsSocket: true)
        };
    }

    /// <summary>True when <paramref name="exception"/> (or an inner one) is a blocked-destination refusal.</summary>
    public static bool IsBlockedDestination(Exception exception)
    {
        for (var e = exception; e is not null; e = e.InnerException)
        {
            if (e is BlockedDestinationException)
                return true;
        }

        return false;
    }

    /// <summary>
    /// The scraper's primary handler: <see cref="Create"/> with the operator's <see cref="UpstreamProxy"/>
    /// for its listed domains, following redirects.
    /// </summary>
    public static IHttpClientBuilder UsePublicAddressesWithUpstreamProxy(this IHttpClientBuilder builder) =>
        builder.ConfigurePrimaryHttpMessageHandler(sp =>
            new PageRedirectHandler(Create(
                upstream: sp.GetRequiredService<UpstreamProxy>(), decompression: DecompressionMethods.All)));

    /// <summary>
    /// <see cref="Create"/> with the webhook policy: the operator's <see cref="WebhookAddressPolicy.AllowedNetworks"/> are also reachable. The check still
    /// runs on the resolved, pinned address of every hop.
    /// </summary>
    public static IHttpClientBuilder UseWebhookAddressPolicy(this IHttpClientBuilder builder) =>
        builder.ConfigurePrimaryHttpMessageHandler(sp =>
            Create(isBlocked: sp.GetRequiredService<WebhookAddressPolicy>().IsBlocked));
}

public sealed class BlockedDestinationException() : IOException(PublicAddressHandler.BlockedMessage);
