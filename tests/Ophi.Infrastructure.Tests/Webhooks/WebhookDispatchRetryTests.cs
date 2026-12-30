using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Ophi.Domain.Entities;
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

    [Fact]
    public async Task DispatchAsync_ReturnsTheFailedTargets_AndARetryTellsARejectionFromAnOutage()
    {
        var ct = TestContext.Current.CancellationToken;
        var (db, connection) = TestDbContextFactory.Create();
        using var _ = connection;
        using var __ = db;
        var user = TestEntityFactory.User(Guid.NewGuid()).Build();
        db.Users.Add(user);
        WebhookTarget Target(string host) => new()
        {
            Id = Guid.NewGuid(), UserId = user.Id, Name = host, Url = $"https://{host}.example/hook", IsEnabled = true, Events = [WebhookEvents.AlertFired]
        };
        var (up, down, gone) = (Target("up"), Target("down"), Target("gone"));
        db.WebhookTargets.AddRange(up, down, gone);
        await db.SaveChangesAsync(ct);
        var handler = new HostHandler { ["up.example"] = HttpStatusCode.OK, ["down.example"] = HttpStatusCode.BadGateway, ["gone.example"] = HttpStatusCode.NotFound };
        using var http = new HttpClient(handler);
        var service = new WebhookDispatchService(db, http, TimeProvider.System, NullLogger<WebhookDispatchService>.Instance);

        var retries = await service.DispatchAsync(WebhookEvents.AlertFired, user.Id,
            new WebhookPayload(Guid.NewGuid(), "Tent", "https://shop.example/tent", 100m, 80m, "EUR", DateTime.UtcNow), ct);

        retries.Select(r => r.TargetId).Should().BeEquivalentTo([down.Id, gone.Id]);
        (await service.RetryAsync(retries.Single(r => r.TargetId == gone.Id), ct)).Should().BeFalse("a 404 does not pass");
        var retry = retries.Single(r => r.TargetId == down.Id);
        retry.Json.Should().Contain("\"product_name\":\"Tent\"");

        // Still down: throws, so that the message is scheduled again.
        await FluentActions.Awaiting(() => service.RetryAsync(retry, ct)).Should().ThrowAsync<HttpRequestException>();

        handler["down.example"] = HttpStatusCode.OK;
        handler.Sent.Clear();
        (await service.RetryAsync(retry, ct)).Should().BeTrue();
        handler.Sent.Should().Equal(("down.example", retry.Json));

        // The user turned the target off meanwhile.
        down.IsEnabled = false;
        await db.SaveChangesAsync(ct);
        handler.Sent.Clear();
        await service.RetryAsync(retry, ct);
        handler.Sent.Should().BeEmpty();
    }

    private sealed class HostHandler : Dictionary<string, HttpStatusCode>
    {
        public System.Collections.Concurrent.ConcurrentQueue<(string Host, string Body)> Sent { get; } = [];
        public static implicit operator HttpMessageHandler(HostHandler hosts) => new Inner(hosts);

        private sealed class Inner(HostHandler hosts) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                hosts.Sent.Enqueue((request.RequestUri!.Host, await request.Content!.ReadAsStringAsync(cancellationToken)));
                return new HttpResponseMessage(hosts[request.RequestUri.Host]);
            }
        }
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
