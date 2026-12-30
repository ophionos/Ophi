using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Ophi.Infrastructure.Net;

namespace Ophi.Infrastructure.Tests.Net;

/// <summary>Redirects, cookies and response bodies of the two kinds of client that reach user-chosen URLs.</summary>
public class UserUrlClientTests
{
    private const string Ok = "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HttpMessageHandler Loopback() =>
        PublicAddressHandler.Create((_, _) => Task.FromResult<IPAddress[]>([IPAddress.Loopback]), _ => false);

    private static string Redirect(int status, string location, string? cookie = null) =>
        $"HTTP/1.1 {status} Redirect\r\nLocation: {location}\r\n{(cookie is null ? "" : $"Set-Cookie: {cookie}\r\n")}Content-Length: 0\r\nConnection: close\r\n\r\n";

    private static Task Post(HttpClient client, string url) =>
        client.PostToUserEndpointAsync(new Uri(url), () => JsonContent.Create(new { a = 1 }), Ct);

    [Fact]
    public async Task Page_CookieSetOnARedirect_IsSentOnTheNextHopButNotOnTheNextLoad()
    {
        await using var server = await LoopbackServer.StartAsync(head =>
            head.Contains("region=de") ? Ok : Redirect(302, "/item", "region=de; Path=/"));
        using var client = new HttpClient(new PageRedirectHandler(Loopback()));

        using var first = await client.GetAsync($"http://shop.test:{server.Port}/item", Ct);
        using var second = await client.GetAsync($"http://shop.test:{server.Port}/item", Ct);

        first.StatusCode.Should().Be(HttpStatusCode.OK);
        first.RequestMessage!.RequestUri!.AbsolutePath.Should().Be("/item");
        second.StatusCode.Should().Be(HttpStatusCode.OK);
        server.Requests.Select(r => r.Contains("region=de")).Should().Equal(false, true, false, true);
    }

    [Fact]
    public async Task Page_RedirectLoop_EndsWithTheRedirectResponse()
    {
        await using var server = await LoopbackServer.StartAsync(Redirect(302, "/again"));
        using var client = new HttpClient(new PageRedirectHandler(Loopback()));

        using var response = await client.GetAsync($"http://shop.test:{server.Port}/", Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Found);
        server.Connections.Should().Be(21);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task Post_MovedEndpoint_GetsThePostWithItsBody(int status)
    {
        await using var server = await LoopbackServer.StartAsync(head =>
            head.Contains(" /new ") ? Ok : Redirect(status, "/new"));
        using var client = new HttpClient(Loopback());

        await Post(client, $"http://hook.test:{server.Port}/old");

        server.Requests.Should().HaveCount(2);
        server.Requests.Last().Should().StartWith("POST /new ").And.Contain("Content-Type: application/json");
    }

    [Fact]
    public async Task Post_FoundPointingToAResultPage_CountsAsDelivered()
    {
        await using var server = await LoopbackServer.StartAsync(Redirect(302, "/result"));
        using var client = new HttpClient(Loopback());

        await Post(client, $"http://hook.test:{server.Port}/exec");

        server.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task Post_RedirectWithoutAUsableTarget_IsReportedAsFailed()
    {
        await using var server = await LoopbackServer.StartAsync(Redirect(301, "ftp://elsewhere.test/"));
        using var client = new HttpClient(Loopback());

        var act = () => Post(client, $"http://hook.test:{server.Port}/");

        (await act.Should().ThrowAsync<HttpRequestException>()).Which.StatusCode.Should().Be(HttpStatusCode.MovedPermanently);
    }

    [Fact]
    public async Task Post_EndpointAnnouncingAHugeBody_DoesNotWaitForIt()
    {
        // The body never arrives; a client that buffers it fails with "response ended prematurely".
        await using var server = await LoopbackServer.StartAsync("HTTP/1.1 200 OK\r\nContent-Length: 2000000000\r\n\r\nx");
        using var client = new HttpClient(Loopback());

        await Post(client, $"http://hook.test:{server.Port}/");

        server.Requests.Should().ContainSingle();
    }
}
