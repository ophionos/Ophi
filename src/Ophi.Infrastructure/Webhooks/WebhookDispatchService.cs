using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Ophi.Infrastructure.Metrics;
using Ophi.Infrastructure.Persistence;

namespace Ophi.Infrastructure.Webhooks;

public class WebhookDispatchService(
    OphiDbContext dbContext,
    HttpClient httpClient,
    TimeProvider timeProvider,
    ILogger<WebhookDispatchService> logger) : IWebhookDispatchService
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    public Task DispatchAsync(string eventType, Guid userId, WebhookPayload payload, CancellationToken ct = default) =>
        DispatchJsonAsync(eventType, userId, ProductBody(eventType, payload), ct);

    public Task DispatchBasketAlertAsync(Guid userId, BasketAlertWebhookPayload payload, CancellationToken ct = default) =>
        DispatchJsonAsync(WebhookEvents.BasketAlertFired, userId, JsonSerializer.Serialize(new
        {
            Event = WebhookEvents.BasketAlertFired,
            payload.BasketId,
            payload.BasketName,
            payload.Store,
            payload.Total,
            payload.TargetTotal,
            payload.Currency,
            payload.Url,
            payload.Timestamp
        }, SerializerOptions), ct);

    private async Task DispatchJsonAsync(string eventType, Guid userId, string json, CancellationToken ct)
    {
        var targets = await dbContext.WebhookTargets
            .Where(t => t.UserId == userId && t.IsEnabled)
            .ToListAsync(ct);

        var matching = targets.Where(t => t.Events.Contains(eventType, StringComparer.OrdinalIgnoreCase)).ToList();

        await Task.WhenAll(matching.Select(target => SafePostAsync(target.Url, target.Name, target.Id, eventType, json, ct)));
    }

    private static string ProductBody(string eventType, WebhookPayload payload) =>
        JsonSerializer.Serialize(new
        {
            Event = eventType,
            ProductId = payload.ProductId,
            ProductName = payload.ProductName,
            Url = payload.ProductUrl,
            OldPrice = payload.OldPrice,
            NewPrice = payload.NewPrice,
            Currency = payload.Currency,
            Timestamp = payload.Timestamp
        }, SerializerOptions);

    /// <summary>
    /// The only error a webhook test returns. The raw failure ("connection refused", a timeout, an HTTP
    /// status) would let a caller probe which hosts and ports exist behind the server.
    /// </summary>
    public const string TestFailedMessage = "The webhook could not be delivered. Check the URL and that the endpoint accepts POST requests.";

    public async Task<(bool Success, string? Error)> SendTestAsync(string url, CancellationToken ct = default)
    {
        var payload = new WebhookPayload(
            ProductId: Guid.Empty,
            ProductName: "Test Product",
            ProductUrl: "https://example.com/product",
            OldPrice: 99.99m,
            NewPrice: 79.99m,
            Currency: "USD",
            Timestamp: timeProvider.GetUtcNow().UtcDateTime
        );

        try
        {
            await PostAsync(url, ProductBody("test", payload), ct);
            return (true, null);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Exception type only: the message can carry the target host, and the URL can carry a token.
            logger.LogInformation("Webhook test failed: {ExceptionType}", ex.GetType().Name);
            return (false, TestFailedMessage);
        }
    }

    private async Task SafePostAsync(string url, string targetName, Guid targetId, string eventType, string json, CancellationToken ct)
    {
        try
        {
            await PostAsync(url, json, ct);
            AppMetrics.WebhookDispatchTotal.WithLabels(eventType, "success").Inc();
            logger.LogDebug("Webhook dispatched: {TargetName} ({TargetId}) event={Event}", targetName, targetId, eventType);
        }
        catch (Exception ex)
        {
            AppMetrics.WebhookDispatchTotal.WithLabels(eventType, "failure").Inc();
            logger.LogWarning(ex, "Webhook dispatch failed for target {TargetName} ({TargetId})", targetName, targetId);
        }
    }

    private async Task PostAsync(string url, string json, CancellationToken ct)
    {
        Exception? lastException = null;

        for (var attempt = 0; attempt <= 2; attempt++)
        {
            if (attempt > 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt), ct); // 1s, then 2s
            }

            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(10));
                using var content = new StringContent(json, Encoding.UTF8, "application/json");
                using var response = await httpClient.PostAsync(url, content, cts.Token);

                if (response.IsSuccessStatusCode)
                    return;

                // 5xx, 408 and 429 are transient; any other 4xx is rejected below the try
                lastException = new HttpRequestException(
                    $"Webhook target returned HTTP {(int)response.StatusCode}", null, response.StatusCode);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastException = ex;
            }

            // Outside the try, or the catch above would swallow it and retry a misconfigured target
            if (lastException is HttpRequestException { StatusCode: { } status }
                && (int)status is >= 400 and < 500
                && status is not (HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests))
                throw lastException;
        }

        throw lastException!;
    }
}
