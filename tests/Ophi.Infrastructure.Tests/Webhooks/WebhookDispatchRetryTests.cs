using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Ophi.Infrastructure.Webhooks;
using Ophi.TestHelpers;

namespace Ophi.Infrastructure.Tests.Webhooks;

public class WebhookDispatchRetryTests
{
    [Theory]
    [InlineData(HttpStatusCode.NotFound, 1)]
    [InlineData(HttpStatusCode.BadRequest, 1)]
    [InlineData(HttpStatusCode.RequestTimeout, 3)]
    [InlineData(HttpStatusCode.TooManyRequests, 3)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 3)]
    public async Task SendTestAsync_OnErrorStatus_RetriesOnlyTransientStatuses(HttpStatusCode status, int expectedRequests)
    {
        var (db, connection) = TestDbContextFactory.Create();
        using var _ = connection;
        using var __ = db;
        var handler = new CountingHandler(status);
        using var http = new HttpClient(handler);
        var service = new WebhookDispatchService(db, http, TimeProvider.System, NullLogger<WebhookDispatchService>.Instance);

        var (success, _) = await service.SendTestAsync("https://hooks.example.com/x", TestContext.Current.CancellationToken);

        success.Should().BeFalse();
        handler.Requests.Should().Be(expectedRequests);
    }

    private sealed class CountingHandler(HttpStatusCode status) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(status));
        }
    }
}
