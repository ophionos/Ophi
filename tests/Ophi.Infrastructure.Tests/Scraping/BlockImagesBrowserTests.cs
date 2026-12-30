using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Ophi.Infrastructure.Net;
using Ophi.Infrastructure.Scraping;
using Ophi.Infrastructure.Tests.Net;

namespace Ophi.Infrastructure.Tests.Scraping;

public class BlockImagesBrowserTests
{
    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NewPage_LoadsImagesUnlessBlocked_AndKeepsTheirAddress(bool block)
    {
        const string body = "<title>P</title><img id=i src=/pic.png>";
        await using var store = await LoopbackServer.StartAsync(request =>
            $"HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}");
        await using var browsers = new PlaywrightBrowserManager(
            NullLogger<PlaywrightBrowserManager>.Instance,
            startProxy: () => PinnedSocksProxy.Start(isBlocked: _ => false),
            blockImages: block);

        var page = await browsers.NewPageAsync();
        await page.GotoAsync($"http://127.0.0.1:{store.Port}/product");

        (await page.GetAttributeAsync("#i", "src")).Should().Be("/pic.png");
        store.Requests.Any(r => r.Contains("/pic.png")).Should().Be(!block);
        await page.Context.CloseAsync();
    }

    [Fact]
    public void AddInfrastructure_WithBlockImages_ResolvesTheBrowserManager()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInfrastructure(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [PlaywrightBrowserManager.BlockImagesKey] = "true" }).Build());

        var manager = services.BuildServiceProvider().GetRequiredService<IPlaywrightBrowserManager>();

        manager.Should().BeOfType<PlaywrightBrowserManager>();
    }
}
