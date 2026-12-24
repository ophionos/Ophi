using System.Net.Http.Json;
using System.Net;
using FluentAssertions;
using Ophi.Infrastructure.Metrics;

namespace Ophi.Api.Tests.Integration;

public class MetricsEndpointTests(OphiWebApplicationFactory factory) : IsolatedIntegrationTest(factory), IClassFixture<OphiWebApplicationFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    [Fact]
    public async Task Metrics_ReturnsOk()
    {
        var response = await _client.GetAsync("/metrics", TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Metrics_ReturnsPrometheusFormat()
    {
        var response = await _client.GetAsync("/metrics", TestContext.Current.CancellationToken);
        var content = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        // Prometheus text format includes standard process metrics
        content.Should().Contain("# HELP");
        content.Should().Contain("# TYPE");
    }

    [Fact]
    public async Task Metrics_IncludesCustomMetrics()
    {
        // Labeled metrics only appear after at least one observation
        AppMetrics.ScrapeDurationSeconds.WithLabels("test.example.com").Observe(0.1);

        var response = await _client.GetAsync("/metrics", TestContext.Current.CancellationToken);
        var content = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        content.Should().Contain("ophi_scrape_duration_seconds");
    }

    [Fact]
    public async Task Metrics_IncludesHttpMetrics()
    {
        // Make a request first to generate HTTP metrics
        await _client.GetAsync("/health/live", TestContext.Current.CancellationToken);

        var response = await _client.GetAsync("/metrics", TestContext.Current.CancellationToken);
        var content = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        content.Should().Contain("http_request");
    }

    [Fact]
    public async Task Metrics_IncludesSecurityHeaders()
    {
        var response = await _client.GetAsync("/metrics", TestContext.Current.CancellationToken);

        response.Headers.GetValues("X-Content-Type-Options").Should().Contain("nosniff");
    }

    [Fact]
    public async Task Metrics_FailedLogin_IsCountedWithItsRealStatusCode()
    {
        // Slices signal errors by throwing; ExceptionMiddleware sets the status. Metrics must run outside it.
        var login = await _client.PostAsJsonAsync("/api/v1/auth/login", new { Email = "nobody@example.com", Password = "WrongPassword1" }, TestContext.Current.CancellationToken);
        login.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var content = await _client.GetStringAsync("/metrics", TestContext.Current.CancellationToken);

        content.Split('\n').Should().Contain(l =>
            l.StartsWith("http_request_duration_seconds_count") && l.Contains("code=\"401\"") && l.Contains("auth/login"));
    }
}
