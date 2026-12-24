using System.Text.Json;
using Microsoft.Extensions.Logging;
using Ophi.Infrastructure.Formatting;

namespace Ophi.Infrastructure.Discord;

public class DiscordWebhookService(
    HttpClient httpClient,
    TimeProvider timeProvider,
    ILogger<DiscordWebhookService> logger) : IDiscordService
{
    // Discord rejects the whole message when a field is over its limit
    private const int MaxTitleLength = 256;
    private const int MaxFieldNameLength = 256;
    private const int MaxFieldValueLength = 1024;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    public Task SendPriceAlertAsync(DiscordPriceAlert alert, string webhookUrl, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(webhookUrl))
        {
            logger.LogDebug("No webhook URL provided, skipping Discord notification");
            return Task.CompletedTask;
        }

        return PostAlertAsync(alert, webhookUrl, cancellationToken);
    }

    private async Task PostAlertAsync(DiscordPriceAlert alert, string webhookUrl, CancellationToken cancellationToken)
    {
        var payload = new
        {
            embeds = new[]
            {
                new
                {
                    title = TextTruncator.Truncate(
                        alert.Store is null ? $"Price Alert: {alert.ProductName}" : $"Basket Alert: {alert.ProductName}",
                        MaxTitleLength),
                    url = string.IsNullOrWhiteSpace(alert.ProductUrl) ? null : alert.ProductUrl,
                    color = 3066993, // Green
                    fields = new[]
                    {
                        new { name = TextTruncator.Truncate(alert.Store is null ? "Current Price" : $"Total at {alert.Store}", MaxFieldNameLength), value = TextTruncator.Truncate($"{alert.Currency} {PriceFormatter.FormatPrice(alert.CurrentPrice)}", MaxFieldValueLength), inline = true },
                        new { name = "Target", value = TextTruncator.Truncate(AlertTargetFormatter.Describe(alert.TargetPrice, alert.Condition, alert.Currency), MaxFieldValueLength), inline = true }
                    },
                    footer = new { text = "Ophi Price Tracker" },
                    timestamp = timeProvider.GetUtcNow().UtcDateTime.ToString("o")
                }
            }
        };

        var json = JsonSerializer.Serialize(payload, SerializerOptions);
        var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");

        var response = await httpClient.PostAsync(webhookUrl, content, cancellationToken);
        response.EnsureSuccessStatusCode();

        logger.LogInformation("Discord notification sent for product {ProductName}", alert.ProductName);
    }
}
