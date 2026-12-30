using FluentAssertions;
using Microsoft.Data.Sqlite;
using Ophi.Domain.Entities;
using Ophi.Domain.Enums;
using Ophi.Infrastructure.Persistence;
using Ophi.Infrastructure.Tests.Helpers;
using Ophi.TestHelpers;
using Ophi.Worker.Services;

namespace Ophi.Infrastructure.Tests.Services;

public class PriceCheckDispatcherQueryTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly OphiDbContext _dbContext;
    private readonly Guid _userId;
    private readonly Guid _productId;
    private readonly Guid _productUrlId;

    public PriceCheckDispatcherQueryTests()
    {
        (_dbContext, _connection) = TestDbContextFactory.Create();
        _userId = Guid.NewGuid();
        _productId = Guid.NewGuid();
        _productUrlId = Guid.NewGuid();

        _dbContext.Users.Add(new User
        {
            Id = _userId,
            Email = "test@example.com",
            Name = "Test User",
            PasswordHash = "hash"
        });

        _dbContext.Products.Add(new Product
        {
            Id = _productId,
            Name = "Test Product",
            UserId = _userId,
            Status = ProductStatus.Active
        });

        _dbContext.ProductUrls.Add(new ProductUrl
        {
            Id = _productUrlId,
            Url = "https://example.com/product",
            ProductId = _productId,
            Status = ProductUrlStatus.Active
        });

        _dbContext.SaveChanges();
    }

    [Fact]
    public async Task StampHeartbeatAsync_Twice_KeepsOneRowWithTheLatestTime()
    {
        var first = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        foreach (var now in new[] { first, first.AddMinutes(1) })
            await PriceCheckDispatcher.StampHeartbeatAsync(_dbContext, now, TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);

        _dbContext.ChangeTracker.Clear();
        var beat = _dbContext.WorkerHeartbeats.Should().ContainSingle().Subject;
        beat.LastSeenAt.Should().Be(first.AddMinutes(1));
        beat.StaleAfter.Should().Be(first.AddMinutes(11));
    }

    [Fact]
    public async Task BuildDueProductUrlQuery_WithNoCacheTtl_DispatchesDueUrl()
    {
        var url = _dbContext.ProductUrls.First(pu => pu.Id == _productUrlId);
        url.MarkChecked(DateTime.UtcNow.AddMinutes(-120)); // 2 hours ago, well past default 60m interval
        _dbContext.SaveChanges();

        var now = DateTime.UtcNow;
        var result = await PriceCheckDispatcher.SelectDueProductUrlIdsAsync(_dbContext.ProductUrls, now, 100, TestContext.Current.CancellationToken);

        result.Should().Contain(_productUrlId);
    }

    [Fact]
    public async Task BuildDueProductUrlQuery_WithNullLastCheckedAt_IncludesUrl()
    {
        // LastCheckedAt is null (never scraped) — should always be included regardless of cache TTL
        var user = _dbContext.Users.First(u => u.Id == _userId);
        user.ScrapeCacheTtlMinutes = 60;
        _dbContext.SaveChanges();

        var now = DateTime.UtcNow;
        var result = await PriceCheckDispatcher.SelectDueProductUrlIdsAsync(_dbContext.ProductUrls, now, 100, TestContext.Current.CancellationToken);

        result.Should().Contain(_productUrlId);
    }

    [Fact]
    public async Task BuildDueProductUrlQuery_WithCacheTtl_SkipsRecentlyScrapedUrl()
    {
        var user = _dbContext.Users.First(u => u.Id == _userId);
        user.ScrapeCacheTtlMinutes = 60;

        var product = _dbContext.Products.First(p => p.Id == _productId);
        product.CheckIntervalMinutes = 15; // Due every 15 min

        var url = _dbContext.ProductUrls.First(pu => pu.Id == _productUrlId);
        url.MarkChecked(DateTime.UtcNow.AddMinutes(-30)); // 30 min ago — past 15m interval, but within 60m cache TTL

        _dbContext.SaveChanges();

        var now = DateTime.UtcNow;
        var result = await PriceCheckDispatcher.SelectDueProductUrlIdsAsync(_dbContext.ProductUrls, now, 100, TestContext.Current.CancellationToken);

        result.Should().NotContain(_productUrlId);
    }

    [Fact]
    public async Task BuildDueProductUrlQuery_WithExpiredCacheTtl_IncludesUrl()
    {
        var user = _dbContext.Users.First(u => u.Id == _userId);
        user.ScrapeCacheTtlMinutes = 60;

        var product = _dbContext.Products.First(p => p.Id == _productId);
        product.CheckIntervalMinutes = 15;

        var url = _dbContext.ProductUrls.First(pu => pu.Id == _productUrlId);
        url.MarkChecked(DateTime.UtcNow.AddMinutes(-90)); // 90 min ago — past both 15m interval and 60m cache TTL

        _dbContext.SaveChanges();

        var now = DateTime.UtcNow;
        var result = await PriceCheckDispatcher.SelectDueProductUrlIdsAsync(_dbContext.ProductUrls, now, 100, TestContext.Current.CancellationToken);

        result.Should().Contain(_productUrlId);
    }

    [Fact]
    public async Task BuildDueProductUrlQuery_WithNoCacheTtlSet_DoesNotFilterByCacheTtl()
    {
        // User has no cache TTL — URL should be dispatched based on check interval only
        var product = _dbContext.Products.First(p => p.Id == _productId);
        product.CheckIntervalMinutes = 15;

        var url = _dbContext.ProductUrls.First(pu => pu.Id == _productUrlId);
        url.MarkChecked(DateTime.UtcNow.AddMinutes(-20)); // 20 min ago — past 15m interval, no cache TTL

        _dbContext.SaveChanges();

        var now = DateTime.UtcNow;
        var result = await PriceCheckDispatcher.SelectDueProductUrlIdsAsync(_dbContext.ProductUrls, now, 100, TestContext.Current.CancellationToken);

        result.Should().Contain(_productUrlId);
    }

    [Fact]
    public async Task SelectDueProductUrls_RespectsPerProductOverride_LongerInterval()
    {
        // Product has a 4-hour interval; URL was last checked 1 hour ago.
        // Two-stage refactor must NOT dispatch this URL (passes stage-1 stale-floor of 15min
        // but fails stage-2 cascade against the per-product 240-min interval).
        var product = _dbContext.Products.First(p => p.Id == _productId);
        product.CheckIntervalMinutes = 240;

        var url = _dbContext.ProductUrls.First(pu => pu.Id == _productUrlId);
        url.MarkChecked(DateTime.UtcNow.AddMinutes(-60));

        _dbContext.SaveChanges();

        var now = DateTime.UtcNow;
        var result = await PriceCheckDispatcher.SelectDueProductUrlIdsAsync(_dbContext.ProductUrls, now, 100, TestContext.Current.CancellationToken);

        result.Should().NotContain(_productUrlId);
    }

    [Fact]
    public async Task SelectDueProductUrls_RespectsPerProductOverride_ShorterInterval()
    {
        // Product has a 15-min interval; URL was last checked 30 minutes ago.
        // Cascade resolves to 15min, so the URL is due despite the user default being 60min.
        var user = _dbContext.Users.First(u => u.Id == _userId);
        user.DefaultCheckIntervalMinutes = 60;

        var product = _dbContext.Products.First(p => p.Id == _productId);
        product.CheckIntervalMinutes = 15;

        var url = _dbContext.ProductUrls.First(pu => pu.Id == _productUrlId);
        url.MarkChecked(DateTime.UtcNow.AddMinutes(-30));

        _dbContext.SaveChanges();

        var now = DateTime.UtcNow;
        var result = await PriceCheckDispatcher.SelectDueProductUrlIdsAsync(_dbContext.ProductUrls, now, 100, TestContext.Current.CancellationToken);

        result.Should().Contain(_productUrlId);
    }

    [Fact]
    public async Task SelectDueProductUrlIds_WithBackoffInFuture_SkipsUrl()
    {
        var url = _dbContext.ProductUrls.First(pu => pu.Id == _productUrlId);
        url.RecordFailure("HTTP 500", DateTime.UtcNow.AddHours(-1));
        url.RecordFailure("HTTP 500", DateTime.UtcNow.AddHours(-1)); // backoff until 1h from now
        url.MarkChecked(DateTime.UtcNow.AddHours(-1));
        _dbContext.SaveChanges();

        var result = await PriceCheckDispatcher.SelectDueProductUrlIdsAsync(
            _dbContext.ProductUrls, DateTime.UtcNow, 100, TestContext.Current.CancellationToken);

        result.Should().NotContain(_productUrlId);
    }

    [Fact]
    public async Task SelectDueProductUrlIds_WithBackoffElapsed_IncludesUrl()
    {
        var url = _dbContext.ProductUrls.First(pu => pu.Id == _productUrlId);
        url.RecordFailure("HTTP 500", DateTime.UtcNow.AddHours(-3));
        url.RecordFailure("HTTP 500", DateTime.UtcNow.AddHours(-3)); // backoff ended 1h ago
        _dbContext.SaveChanges();

        var result = await PriceCheckDispatcher.SelectDueProductUrlIdsAsync(
            _dbContext.ProductUrls, DateTime.UtcNow, 100, TestContext.Current.CancellationToken);

        result.Should().Contain(_productUrlId);
    }

    [Fact]
    public async Task SelectDueProductUrlIds_WithManyOlderBackedOffUrls_StillSelectsDueUrl()
    {
        // Stage 1 takes the oldest batchSize * 5 candidates. A backed-off URL is never re-stamped,
        // so it stays the oldest; filtering backoff only in memory let such URLs fill the window
        // and starve every URL that was really due.
        const int batchSize = 2;
        var now = DateTime.UtcNow;
        for (var i = 0; i < batchSize * 5 + 3; i++)
        {
            var backedOff = new ProductUrl
            {
                Id = Guid.NewGuid(),
                Url = $"https://example.com/blocked/{i}",
                ProductId = _productId
            };
            backedOff.RecordFailure("HTTP 500", now);
            backedOff.RecordFailure("HTTP 500", now);
            backedOff.MarkChecked(now.AddDays(-2));
            _dbContext.ProductUrls.Add(backedOff);
        }

        var url = _dbContext.ProductUrls.First(pu => pu.Id == _productUrlId);
        url.MarkChecked(now.AddHours(-2));
        _dbContext.SaveChanges();

        var result = await PriceCheckDispatcher.SelectDueProductUrlIdsAsync(
            _dbContext.ProductUrls, now, batchSize, TestContext.Current.CancellationToken);

        result.Should().ContainSingle().Which.Should().Be(_productUrlId);
    }

    public void Dispose()
    {
        _dbContext.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task SelectDueProductUrlIds_ManyOlderUrlsThatAreNotDue_StillFindsTheDueOne()
    {
        // Daily URLs checked hours ago are older than a due hourly one. They must not fill the scan window.
        const int batchSize = 2;
        var daily = new Product { Id = Guid.NewGuid(), Name = "Daily", UserId = _userId, Status = ProductStatus.Active, CheckIntervalMinutes = 1440 };
        _dbContext.Products.Add(daily);
        for (var i = 0; i < batchSize * 6; i++)
        {
            _dbContext.ProductUrls.Add(TestEntityFactory.ProductUrl(daily.Id).LastCheckedAt(DateTime.UtcNow.AddHours(-10)).Build());
        }
        _dbContext.ProductUrls.First(pu => pu.Id == _productUrlId).MarkChecked(DateTime.UtcNow.AddMinutes(-90));
        _dbContext.SaveChanges();

        var result = await PriceCheckDispatcher.SelectDueProductUrlIdsAsync(
            _dbContext.ProductUrls, DateTime.UtcNow, batchSize, TestContext.Current.CancellationToken);

        result.Should().Equal(_productUrlId);
    }

    [Theory]
    [InlineData(ProductStatus.Error, ScrapeErrorCategory.NetworkError, true)]
    [InlineData(ProductStatus.Error, ScrapeErrorCategory.ServerError, true)]
    [InlineData(ProductStatus.Error, ScrapeErrorCategory.NotFound, false)]
    [InlineData(ProductStatus.Error, ScrapeErrorCategory.ParseError, false)]
    [InlineData(ProductStatus.Paused, ScrapeErrorCategory.NetworkError, false)]
    public async Task SelectDueProductUrlIds_StoppedProduct_RetriesOnlyATemporaryFailure(
        ProductStatus status, ScrapeErrorCategory category, bool due)
    {
        var product = new Product { Id = Guid.NewGuid(), Name = "Stopped", UserId = _userId, Status = status };
        var url = new ProductUrl { Id = Guid.NewGuid(), Url = "https://example.com/stopped", ProductId = product.Id };
        for (var i = 0; i < 3; i++) url.RecordFailure("failed", DateTime.UtcNow.AddDays(-2), category);
        _dbContext.Products.Add(product);
        _dbContext.ProductUrls.Add(url);
        _dbContext.SaveChanges();

        var result = await PriceCheckDispatcher.SelectDueProductUrlIdsAsync(
            _dbContext.ProductUrls, DateTime.UtcNow, 100, TestContext.Current.CancellationToken);

        result.Contains(url.Id).Should().Be(due);
    }
}
