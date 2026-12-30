using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Ophi.Infrastructure.Discord;
using Ophi.Infrastructure.Push;
using Ophi.Infrastructure.Email;
using Ophi.Infrastructure.Persistence;
using Ophi.Infrastructure.Scraping;
using Ophi.Infrastructure.Scraping.Adapters;
using Ophi.Infrastructure.Webhooks;

using Ophi.Infrastructure.Net;

namespace Ophi.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        // Database provider — DB_PROVIDER selects postgres (default) or sqlite.
        // We standardized on Postgres for ALL real deployments; migrations
        // are Postgres-only. SQLite is now test-only: the unit/integration test harnesses build
        // their own SQLite DbContext (UseSqlite + EnsureCreated, never Migrate) and don't go
        // through this default. Selecting sqlite at runtime is therefore only for those harnesses.
        var provider = (configuration["DB_PROVIDER"] ?? "postgres").Trim().ToLowerInvariant();
        if (provider == "postgres")
        {
            // Connection string is resolved lazily inside the options lambda (first DbContext
            // resolution), so merely calling AddInfrastructure without DB config never throws —
            // only an actual production resolve (e.g. startup Migrate()) fails fast when unset.
            services.AddDbContext<OphiDbContext>(options =>
            {
                var connectionString = configuration.GetConnectionString("Postgres")
                    ?? configuration["POSTGRES_CONNECTION"]
                    ?? throw new InvalidOperationException(
                        "DB_PROVIDER=postgres (the default) requires a connection string in " +
                        "ConnectionStrings:Postgres (or POSTGRES_CONNECTION).");

                options.UseNpgsql(connectionString,
                    npgsqlOptions => npgsqlOptions.CommandTimeout(30));
            });
        }
        else
        {
            // SQLite — ensure the directory exists before SQLite tries to open the file
            var databasePath = configuration["DATABASE_PATH"] ?? "./data/ophi.db";
            var dbDirectory = Path.GetDirectoryName(Path.GetFullPath(databasePath));
            if (!string.IsNullOrEmpty(dbDirectory))
            {
                Directory.CreateDirectory(dbDirectory);
            }

            services.AddDbContext<OphiDbContext>(options =>
                options.UseSqlite($"Data Source={databasePath}",
                    sqliteOptions => sqliteOptions.CommandTimeout(30)));

            // Enable WAL mode for concurrent read/write (API + Worker share the DB). SQLite-only.
            using var walConnection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={databasePath}");
            walConnection.Open();
            using var walCommand = walConnection.CreateCommand();
            walCommand.CommandText = "PRAGMA journal_mode=WAL;";
            walCommand.ExecuteNonQuery();
        }
        // Scraping - store config providers
        services.AddSingleton<CodeStoreConfigProvider>();
        services.AddScoped<IStoreConfigProvider, CombinedStoreConfigProvider>();

        // Memory cache for store config caching
        services.AddMemoryCache();

        // Scraping services
        // Optional upstream proxy for operator-listed store domains (both scrape paths). Never for
        // webhooks or ntfy: those reach the user's own endpoints.
        services.AddSingleton(UpstreamProxy.FromConfiguration(
            configuration[UpstreamProxy.UrlKey], configuration[UpstreamProxy.DomainsKey]));

        // HTTP-based scraping service (fast, works for most sites)
        services.AddHttpClient<ScrapingService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        }).UsePublicAddressesWithUpstreamProxy();

        // Register HTTP scraping service as keyed service
        services.AddKeyedScoped<IScrapingService, ScrapingService>("http",
            (sp, _) => sp.GetRequiredService<ScrapingService>());

        // Playwright — disabled via DISABLE_PLAYWRIGHT for lightweight deployments
        var disablePlaywright = configuration.GetValue<bool>("DISABLE_PLAYWRIGHT");
        if (disablePlaywright)
        {
            services.AddKeyedSingleton<IScrapingService, NoOpPlaywrightScrapingService>("playwright");
        }
        else
        {
            // Not where challenges are solved: the user has to see the picture.
            var blockImages = configuration.GetValue<bool>(PlaywrightBrowserManager.BlockImagesKey)
                && !configuration.GetValue<bool>(ChallengeSessionManager.EnabledKey);
            services.AddSingleton<IPlaywrightBrowserManager>(sp =>
                ActivatorUtilities.CreateInstance<PlaywrightBrowserManager>(sp, blockImages));
            services.AddScoped<PlaywrightScrapingService>();
            services.AddKeyedScoped<IScrapingService, PlaywrightScrapingService>("playwright",
                (sp, _) => sp.GetRequiredService<PlaywrightScrapingService>());
        }

        services.AddScoped<IStoreClearanceStore, StoreClearanceStore>();

        // Interactive anti-bot solving (API only; needs a browser in the API process).
        services.AddSingleton<IChallengeSessionManager>(sp => new ChallengeSessionManager(
            configuration.GetValue<bool>(ChallengeSessionManager.EnabledKey),
            sp.GetService<IPlaywrightBrowserManager>(),
            sp.GetService<TimeProvider>() ?? TimeProvider.System,
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<ChallengeSessionManager>>()));

        // Hybrid service that tries HTTP first, falls back to Playwright
        services.AddScoped<IScrapingService, HybridScrapingService>();

        // Auto store creation service
        services.AddScoped<IAutoCreateStoreService, AutoCreateStoreService>();

        MimeKit.MailboxAddress? from = null;
        // Email — all four fields must be present together, or none (PORT has a safe default)
        if (!string.IsNullOrEmpty(configuration["SMTP_HOST"]))
        {
            string[] required = ["SMTP_HOST", "SMTP_USER", "SMTP_PASS", "SMTP_FROM"];
            var missing = required.Where(k => string.IsNullOrEmpty(configuration[k])).ToArray();
            if (missing.Length > 0)
            {
                throw new InvalidOperationException(
                    $"SMTP is partially configured. Missing: {string.Join(", ", missing)}. " +
                    "Configure all of SMTP_HOST, SMTP_USER, SMTP_PASS, SMTP_FROM, or leave SMTP_HOST empty to disable email.");
            }
            if (!MimeKit.MailboxAddress.TryParse(configuration["SMTP_FROM"], out from))
                throw new InvalidOperationException("SMTP_FROM is not an email address.");
        }

        var smtpPort = 587;
        if (configuration["SMTP_PORT"] is { Length: > 0 } portText
            && (!int.TryParse(portText, out smtpPort) || smtpPort is < 1 or > 65535))
        {
            throw new InvalidOperationException($"SMTP_PORT is not a port number: '{portText}'.");
        }
        var appUrl = EmailSettings.ParseAppUrl(configuration["APP_URL"]);

        services.Configure<EmailSettings>(options =>
        {
            options.SmtpHost = configuration["SMTP_HOST"] ?? "";
            options.SmtpPort = smtpPort;
            options.SmtpUser = configuration["SMTP_USER"] ?? "";
            options.SmtpPass = configuration["SMTP_PASS"] ?? "";
            options.FromEmail = from?.Address ?? "";
            options.FromName = string.IsNullOrWhiteSpace(from?.Name) ? "Ophi" : from.Name;
            options.AppUrl = appUrl;
        });
        services.AddSingleton<ISmtpClientFactory, SmtpClientFactory>();
        services.AddScoped<IEmailService, EmailService>();

        // Discord (each user's own webhook URL; there is no operator-wide one)
        // RemoveAllLoggers: the webhook URL is the credential, and the default HttpClient logging
        // handlers write the full request URI at Information (only the query string is redacted).
        // Register the interface as the typed client: a separate AddScoped<IDiscordService, ...>
        // resolves the default HttpClient, which drops both the timeout and RemoveAllLoggers.
        services.AddHttpClient<IDiscordService, DiscordWebhookService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(10);
        }).RemoveAllLoggers();

        // Push channels — one operator bot / app; users store only their recipient.
        services.Configure<TelegramSettings>(options =>
        {
            options.BotToken = configuration["TELEGRAM_BOT_TOKEN"] ?? "";
            options.BotUsername = configuration["TELEGRAM_BOT_USERNAME"] ?? "";
        });
        // The bot token is in the URL path (/bot{token}/…) — same reason as Discord above.
        services.AddHttpClient<ITelegramService, TelegramService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(10);
        }).RemoveAllLoggers();
        services.Configure<PushoverSettings>(options =>
        {
            options.AppToken = configuration["PUSHOVER_APP_TOKEN"] ?? "";
        });
        services.AddHttpClient<IPushoverService, PushoverService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(10);
        });

        // ntfy — the user's own topic URL, so the same rules as a webhook: no URI logging (a public
        // topic is readable by anyone who knows it) and the webhook address policy, so a self-hosted
        // ntfy on an operator-allowed LAN or tailnet is reachable.
        services.AddHttpClient<INtfyService, NtfyService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(10);
        }).RemoveAllLoggers().UseWebhookAddressPolicy();

        // Display-currency rates (ECB). Only the worker's ExchangeRateRefresher calls this.
        services.AddHttpClient<Ophi.Infrastructure.Fx.EcbRatesClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
        });

        // Generic outbound webhooks — user target URLs often embed a secret (Slack, ntfy, Home
        // Assistant), so no URI logging here either. Interface-typed for the same reason as Discord.
        // Parsed here so a bad Webhooks:AllowedNetworks fails startup in both the API and the worker.
        services.AddSingleton(WebhookAddressPolicy.FromConfiguration(configuration[WebhookAddressPolicy.ConfigKey]));
        services.AddHttpClient<IWebhookDispatchService, WebhookDispatchService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
        }).RemoveAllLoggers().UseWebhookAddressPolicy();

        return services;
    }
}
