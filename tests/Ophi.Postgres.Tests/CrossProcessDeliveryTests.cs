using FluentAssertions;
using JasperFx.CodeGeneration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Ophi.Domain.Enums;
using Ophi.Domain.Messages.Commands;
using Ophi.Infrastructure;
using Ophi.Infrastructure.Scraping;
using Ophi.Infrastructure.Scraping.Adapters;
using Ophi.TestHelpers;
using Ophi.Worker.Configuration;
using Wolverine;

namespace Ophi.Postgres.Tests;

/// <summary>
/// The whole point of Phase 2: a <c>ScrapeProductUrlCommand</c> published by the split <b>API</b>
/// (no in-process worker) is durably delivered over the Postgres transport to the split <b>Worker</b>
/// and run by the real <see cref="Ophi.Worker.Handlers.ScrapeNewProductHandler"/>. None of the SQLite
/// tiers exercise the transport wiring (it's gated off without a Postgres connection), so this is the
/// only coverage for the deploy path — and the arbiter of the <c>[LocalQueue("scraping")]</c>-vs-listener
/// routing question (if routing were ambiguous, the host would fail to start; if the command never
/// reached the handler, the product would stay Pending).
/// </summary>
[Collection("Postgres")]
public class CrossProcessDeliveryTests(PostgresFixture fixture)
{
    [Fact]
    public async Task ScrapeProductUrlCommand_FromSplitApi_IsHandledBySplitWorker_OverPostgresTransport()
    {
        var conn = fixture.ConnectionString;
        var ct = TestContext.Current.CancellationToken;

        // Seed a Pending product + URL (what AddProduct creates before publishing the command).
        var userId = Guid.NewGuid();
        Guid productId, urlId;
        await using (var ctx = fixture.CreateContext())
        {
            ctx.Users.Add(TestEntityFactory.User(userId).Build());
            var product = TestEntityFactory.Product(userId)
                .WithStatus(ProductStatus.Pending).Named("Loading...").Build();
            var url = TestEntityFactory.ProductUrl(product.Id)
                .WithUrl($"https://example.com/{Guid.NewGuid():N}").Build();
            productId = product.Id;
            urlId = url.Id;
            ctx.Products.Add(product);
            ctx.ProductUrls.Add(url);
            await ctx.SaveChangesAsync(ct);
        }

        var scraper = new CountingScrapingService();

        using var worker = BuildHost(conn, WolverineMode.SplitWorker, scraper);
        using var api = BuildHost(conn, WolverineMode.SplitApi, scrapingOverride: null);

        // Host startup that doesn't throw already proves the routing isn't ambiguous.
        await worker.StartAsync(ct);
        await api.StartAsync(ct);

        // Publish from the split-API bus → routed out to the Postgres transport queue (not handled here).
        var bus = api.Services.GetRequiredService<IMessageBus>();
        await bus.PublishAsync(new ScrapeProductUrlCommand(urlId));

        var becameActive = await WaitForStatusAsync(productId, ProductStatus.Active, TimeSpan.FromSeconds(30), ct);

        await api.StopAsync(ct);
        await worker.StopAsync(ct);

        becameActive.Should().BeTrue(
            "the command published by the split API must be delivered over the Postgres transport and "
            + "handled by the worker's real ScrapeNewProductHandler (Pending → Active)");
        scraper.Count.Should().Be(1, "the handler should have scraped exactly once");
    }

    [Fact]
    public async Task ScrapeProductUrlCommand_InEmbeddedMode_IsHandledInProcess()
    {
        // Embedded mode (ENABLE_WORKER=true) is the single-container deploy config: API + worker in one
        // process, no Postgres listener. The published command must be handled in-process via the local
        // [LocalQueue("scraping")] handler — NOT routed out to the Postgres queue (only SplitApi adds
        // that routing). If it were routed out, nothing would consume it and the product would stay
        // Pending; Pending → Active proves in-process handling with no send-back-out loop.
        var conn = fixture.ConnectionString;
        var ct = TestContext.Current.CancellationToken;

        var userId = Guid.NewGuid();
        Guid productId, urlId;
        await using (var ctx = fixture.CreateContext())
        {
            ctx.Users.Add(TestEntityFactory.User(userId).Build());
            var product = TestEntityFactory.Product(userId)
                .WithStatus(ProductStatus.Pending).Named("Loading...").Build();
            var url = TestEntityFactory.ProductUrl(product.Id)
                .WithUrl($"https://example.com/{Guid.NewGuid():N}").Build();
            productId = product.Id;
            urlId = url.Id;
            ctx.Products.Add(product);
            ctx.ProductUrls.Add(url);
            await ctx.SaveChangesAsync(ct);
        }

        var scraper = new CountingScrapingService();
        using var host = BuildHost(conn, WolverineMode.Embedded, scraper);
        await host.StartAsync(ct);

        var bus = host.Services.GetRequiredService<IMessageBus>();
        await bus.PublishAsync(new ScrapeProductUrlCommand(urlId));

        var becameActive = await WaitForStatusAsync(productId, ProductStatus.Active, TimeSpan.FromSeconds(30), ct);

        await host.StopAsync(ct);

        becameActive.Should().BeTrue("embedded mode must handle ScrapeProductUrlCommand in-process (Pending → Active)");
        scraper.Count.Should().Be(1, "the handler should have scraped exactly once");
    }

    [Fact]
    public async Task ScrapeProductUrlCommand_PublishedWhileWorkerDown_IsDeliveredWhenWorkerStarts()
    {
        // The core durability payoff over the old poll-bridge: publish with NO worker running, the
        // envelope persists in Postgres, and it is delivered exactly once when the worker comes up.
        var conn = fixture.ConnectionString;
        var ct = TestContext.Current.CancellationToken;

        var userId = Guid.NewGuid();
        Guid productId, urlId;
        await using (var ctx = fixture.CreateContext())
        {
            ctx.Users.Add(TestEntityFactory.User(userId).Build());
            var product = TestEntityFactory.Product(userId)
                .WithStatus(ProductStatus.Pending).Named("Loading...").Build();
            var url = TestEntityFactory.ProductUrl(product.Id)
                .WithUrl($"https://example.com/{Guid.NewGuid():N}").Build();
            productId = product.Id;
            urlId = url.Id;
            ctx.Products.Add(product);
            ctx.ProductUrls.Add(url);
            await ctx.SaveChangesAsync(ct);
        }

        // 1. Publish from a split-API host with NO worker running, then dispose the publisher.
        using (var api = BuildHost(conn, WolverineMode.SplitApi, scrapingOverride: null))
        {
            await api.StartAsync(ct);
            await api.Services.GetRequiredService<IMessageBus>()
                .PublishAsync(new ScrapeProductUrlCommand(urlId));
            await api.StopAsync(ct);
        }

        // 2. Nothing consumed it — the product is still Pending, the envelope sits durably in Postgres.
        await using (var ctx = fixture.CreateContext())
        {
            var status = await ctx.Products.Where(p => p.Id == productId).Select(p => p.Status)
                .FirstOrDefaultAsync(ct);
            status.Should().Be(ProductStatus.Pending, "no consumer was running when the command was published");
        }

        // 3. Worker starts later → drains the durable envelope and handles it.
        var scraper = new CountingScrapingService();
        bool becameActive;
        using (var worker = BuildHost(conn, WolverineMode.SplitWorker, scraper))
        {
            await worker.StartAsync(ct);
            becameActive = await WaitForStatusAsync(productId, ProductStatus.Active, TimeSpan.FromSeconds(30), ct);
            await worker.StopAsync(ct);
        }

        becameActive.Should().BeTrue("a command published while the worker was down must be delivered once it starts");
        scraper.Count.Should().Be(1, "the durably-stored command should be handled exactly once");
    }

    [Fact]
    public async Task MessagesStoredByAStoppedWorker_WhileTheApiRuns_AreHandledWhenItStartsAgain()
    {
        // With one shared message store, the API picked up the worker's stored messages, had no handler for
        // them and marked them handled: a worker restart lost every queued check, alert and delivery retry.
        var ct = TestContext.Current.CancellationToken;
        var userId = Guid.NewGuid();
        var products = Enumerable.Range(0, 5)
            .Select(_ => TestEntityFactory.Product(userId).WithStatus(ProductStatus.Pending).Named("Loading...").Build()).ToList();
        var urls = products.Select(p => TestEntityFactory.ProductUrl(p.Id)
            .WithUrl($"https://example.com/{Guid.NewGuid():N}").Build()).ToList();
        await using (var ctx = fixture.CreateContext())
        {
            ctx.Users.Add(TestEntityFactory.User(userId).Build());
            ctx.Products.AddRange(products);
            ctx.ProductUrls.AddRange(urls);
            await ctx.SaveChangesAsync(ct);
        }
        static void PollFast(WolverineOptions opts) => opts.Durability.ScheduledJobPollingTime = TimeSpan.FromMilliseconds(500);

        using var api = BuildHost(fixture.ConnectionString, WolverineMode.SplitApi, scrapingOverride: null, PollFast);
        await api.StartAsync(ct);
        using (var worker = BuildHost(fixture.ConnectionString, WolverineMode.SplitWorker, new CountingScrapingService(), PollFast))
        {
            await worker.StartAsync(ct);
            foreach (var url in urls)
                await worker.Services.GetRequiredService<IMessageBus>()
                    .ScheduleAsync(new ScrapeProductUrlCommand(url.Id), TimeSpan.FromSeconds(3));
            await worker.StopAsync(ct);
        }
        // They come due while only the API is polling.
        await Task.Delay(TimeSpan.FromSeconds(6), ct);

        using var restarted = BuildHost(fixture.ConnectionString, WolverineMode.SplitWorker, new CountingScrapingService(), PollFast);
        await restarted.StartAsync(ct);
        var handled = 0;
        foreach (var product in products)
            if (await WaitForStatusAsync(product.Id, ProductStatus.Active, TimeSpan.FromSeconds(10), ct)) handled++;
        await restarted.StopAsync(ct);
        await api.StopAsync(ct);

        handled.Should().Be(products.Count);
    }

    [Fact]
    public async Task FirstScrape_WhenTheDatabaseGoesAway_LeavesTheProductPendingForTheNextTry()
    {
        // Recorded as a scrape failure, it set the product to Error for good: nothing checks that again.
        var ct = TestContext.Current.CancellationToken;
        var userId = Guid.NewGuid();
        var product = TestEntityFactory.Product(userId).WithStatus(ProductStatus.Pending).Named("Loading...").Build();
        var url = TestEntityFactory.ProductUrl(product.Id).WithUrl($"https://example.com/{Guid.NewGuid():N}").Build();
        await using (var ctx = fixture.CreateContext())
        {
            ctx.Users.Add(TestEntityFactory.User(userId).Build());
            ctx.Products.Add(product);
            ctx.ProductUrls.Add(url);
            await ctx.SaveChangesAsync(ct);
        }

        await using (var db = fixture.CreateContext())
        {
            await db.Database.OpenConnectionAsync(ct);
            var pid = await db.Database.SqlQueryRaw<int>("SELECT pg_backend_pid() AS \"Value\"").SingleAsync(ct);
            var scraper = new Moq.Mock<IScrapingService>();
            scraper.Setup(x => x.ScrapeProductAsync(Moq.It.IsAny<string>(), Moq.It.IsAny<string?>(), Moq.It.IsAny<Guid?>(), Moq.It.IsAny<bool>(), Moq.It.IsAny<CancellationToken>()))
                .Returns(async () =>
                {
                    await using var other = fixture.CreateContext();
                    await other.Database.ExecuteSqlAsync($"SELECT pg_terminate_backend({pid})", ct);
                    return new ScrapingResult { Success = true, Name = "Tent", Price = 1m, Currency = "EUR", StoreId = "amazon" };
                });

            var act = () => Ophi.Worker.Handlers.ScrapeNewProductHandler.HandleAsync(
                new ScrapeProductUrlCommand(url.Id), db, scraper.Object, Moq.Mock.Of<IAutoCreateStoreService>(),
                Moq.Mock.Of<IStoreConfigProvider>(), Microsoft.Extensions.Options.Options.Create(new Ophi.Worker.Settings.WorkerSettings()),
                TimeProvider.System, Moq.Mock.Of<IMessageBus>(), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, ct);
            await act.Should().ThrowAsync<Exception>();
        }

        await using var check = fixture.CreateContext();
        (await check.Products.Where(p => p.Id == product.Id).Select(p => p.Status).SingleAsync(ct)).Should().Be(ProductStatus.Pending);
        var saved = await check.ProductUrls.SingleAsync(u => u.Id == url.Id, ct);
        saved.FailureCount.Should().Be(0);
        saved.InitialScrapeClaimedAt.Should().BeNull("a held claim makes the retries skip it");
    }

    [Fact]
    public async Task PriceUpdatedEvent_WhenRecordingHistoryFails_StillDeliversTheAlert()
    {
        // The alert claim commits before its message goes out. While one chain ran every consumer of the
        // event, a failure in a later one retried into the alert's cooldown, and the alert was lost.
        var ct = TestContext.Current.CancellationToken;
        var userId = Guid.NewGuid();
        var product = TestEntityFactory.Product(userId).Priced(45m).Build();
        await using (var ctx = fixture.CreateContext())
        {
            ctx.Users.Add(TestEntityFactory.User(userId).Build());
            ctx.Products.Add(product);
            ctx.Alerts.Add(TestEntityFactory.Alert(product.Id, userId).WithTarget(50m).Build());
            await ctx.SaveChangesAsync(ct);
        }

        using var worker = BuildHost(fixture.ConnectionString, WolverineMode.SplitWorker, new CountingScrapingService());
        await worker.StartAsync(ct);
        // No such URL: the price point violates its foreign key on every attempt.
        await worker.Services.GetRequiredService<IMessageBus>().PublishAsync(
            new Ophi.Domain.Messages.Events.PriceUpdatedEvent(product.Id, 100m, 45m, "USD", Guid.NewGuid()));

        var delivered = false;
        for (var i = 0; i < 60 && !delivered; i++)
        {
            await Task.Delay(250, ct);
            await using var ctx = fixture.CreateContext();
            delivered = await ctx.Notifications.AnyAsync(n => n.ProductId == product.Id && n.Type == NotificationType.PriceAlert, ct);
        }
        await worker.StopAsync(ct);

        delivered.Should().BeTrue();
    }

    [Fact]
    public async Task AlertEmail_GivenUpAfterTheLastRetry_TellsTheUserInTheApp()
    {
        var ct = TestContext.Current.CancellationToken;
        var userId = Guid.NewGuid();
        var product = TestEntityFactory.Product(userId).Priced(45m).Build();
        var alert = TestEntityFactory.Alert(product.Id, userId).WithTarget(50m).Build();
        await using (var ctx = fixture.CreateContext())
        {
            ctx.Users.Add(TestEntityFactory.User(userId).Build());
            ctx.AddRange(product, alert);
            await ctx.SaveChangesAsync(ct);
        }
        var email = new Moq.Mock<Ophi.Infrastructure.Email.IEmailService>();
        email.Setup(e => e.IsConfigured).Returns(true);
        email.Setup(e => e.SendPriceAlertAsync(Moq.It.IsAny<Ophi.Infrastructure.Email.PriceAlertEmail>(), Moq.It.IsAny<CancellationToken>()))
            .Returns(Task.FromException(new IOException("smtp down")));

        using var worker = BuildHost(fixture.ConnectionString, WolverineMode.SplitWorker, new CountingScrapingService(), opts =>
        {
            opts.Durability.ScheduledJobPollingTime = TimeSpan.FromMilliseconds(500);
            opts.Services.AddSingleton(email.Object);
        });
        await worker.StartAsync(ct);
        await worker.Services.GetRequiredService<IMessageBus>().PublishAsync(new Ophi.Domain.Messages.Events.SendAlertEmailRequested(
            alert.Id, "a@example.com", "A", "Tent", "https://shop.example/tent", 45m, 50m, "EUR"));

        // Skip the four hours: whenever a retry is scheduled, make it due now.
        var notices = new List<string>();
        for (var i = 0; i < 100 && notices.Count == 0; i++)
        {
            await Task.Delay(250, ct);
            await using var ctx = fixture.CreateContext();
            await ctx.Database.ExecuteSqlRawAsync(
                "UPDATE wolverine.wolverine_incoming_envelopes SET execution_time = now() WHERE status = 'Scheduled' AND execution_time > now() AND message_type LIKE '%SendAlertEmailRequested'", ct);
            notices = await ctx.Notifications.Where(n => n.UserId == userId).Select(n => n.Title).ToListAsync(ct);
        }
        await worker.StopAsync(ct);

        notices.Should().Equal("Alert not delivered: Email");
        email.Invocations.Count(i => i.Method.Name == "SendPriceAlertAsync").Should().Be(WolverineConfig.DeliveryRetryDelays.Length + 1);
    }

    [Fact]
    public async Task EmbeddedMode_AFailingApiHandler_FailsAtOnce()
    {
        // The worker's cooldown retries apply inside InvokeAsync too. On the API's own handlers they held a
        // wrong-password response for over five minutes.
        var ct = TestContext.Current.CancellationToken;
        using var host = BuildHost(fixture.ConnectionString, WolverineMode.Embedded, new CountingScrapingService(),
            opts => opts.Discovery.IncludeType(typeof(FailingApiHandler)));
        await host.StartAsync(ct);

        var act = () => host.Services.GetRequiredService<IMessageBus>()
            .InvokeAsync(new FailingApiCommand(), ct, TimeSpan.FromMinutes(1)).WaitAsync(TimeSpan.FromSeconds(10), ct);

        await act.Should().ThrowAsync<InvalidOperationException>();
        await host.StopAsync(ct);
    }

    public record FailingApiCommand;

    public static class FailingApiHandler
    {
        public static void Handle(FailingApiCommand _) => throw new InvalidOperationException("refused");
    }

    private async Task<bool> WaitForStatusAsync(Guid productId, ProductStatus target, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            await using var ctx = fixture.CreateContext();
            var status = await ctx.Products
                .Where(p => p.Id == productId)
                .Select(p => p.Status)
                .FirstOrDefaultAsync(ct);
            if (status == target)
            {
                return true;
            }
            await Task.Delay(250, ct);
        }
        return false;
    }

    private static IHost BuildHost(string conn, WolverineMode mode, IScrapingService? scrapingOverride,
        Action<WolverineOptions>? configure = null)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = conn,
            ["DB_PROVIDER"] = "postgres",
            ["DISABLE_PLAYWRIGHT"] = "true",
        });

        builder.Services.AddInfrastructure(builder.Configuration);
        builder.Services.AddSingleton(TimeProvider.System);

        if (scrapingOverride is not null)
        {
            builder.Services.RemoveAll<IScrapingService>();
            builder.Services.AddScoped<IScrapingService>(_ => scrapingOverride);
        }

        builder.Services.AddWolverine(opts =>
        {
            WolverineConfig.Configure(opts, mode, conn);
            // The entry assembly is the test project, which has no generated handler code.
            opts.CodeGeneration.TypeLoadMode = TypeLoadMode.Dynamic;
            configure?.Invoke(opts);
        });
        return builder.Build();
    }

    private sealed class CountingScrapingService : IScrapingService
    {
        private int _count;
        public int Count => Volatile.Read(ref _count);

        public Task<ScrapingResult> ScrapeProductAsync(
            string url, string? selector = null, Guid? userId = null, bool captureHtml = false, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            // StoreId non-generic so the handler skips auto-store-creation (which needs FetchedHtml).
            return Task.FromResult(new ScrapingResult
            {
                Success = true,
                Name = "Scraped Product",
                Price = 42.00m,
                Currency = "USD",
                StoreId = "amazon"
            });
        }

        public Task<ScrapingResult> ScrapeWithConfigAsync(
            string url, StoreConfig config, CancellationToken cancellationToken = default)
            => ScrapeProductAsync(url, cancellationToken: cancellationToken);
    }
}
