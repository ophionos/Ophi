using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ophi.Api.Features.Account;
using Ophi.Domain.Entities;
using Ophi.Domain.Enums;
using Ophi.Infrastructure.Persistence;
using Ophi.Infrastructure.Settings;
using Ophi.TestHelpers;

namespace Ophi.Api.Tests.Unit.Account;

/// <summary>Restore refuses what the API refuses: the bad item is skipped with a warning.</summary>
public class ImportBackupValidationTests : IDisposable
{
    private const string Selectors = """{"PriceSelectors":[".price"],"NameSelectors":["h1"],"ImageSelectors":["img"]}""";
    private const decimal TooBig = 100_000_000_000_000_000m;

    private readonly SqliteConnection _connection;
    private readonly OphiDbContext _db;
    private readonly Guid _userId = Guid.NewGuid();

    public ImportBackupValidationTests()
    {
        (_db, _connection) = TestDbContextFactory.Create();
        _db.Users.Add(TestEntityFactory.User(_userId).Build());
        _db.SaveChanges();
    }

    private static BackupProductUrl Url(string url, string? category = null) =>
        new(Guid.NewGuid(), url, null, 10m, "USD", null, "active", false, null, "auto", null, category);

    private static BackupProduct Product(string name = "P", string? url = "https://shop.test/p",
        IReadOnlyList<BackupProductUrl>? urls = null, IReadOnlyList<BackupPricePoint>? history = null,
        IReadOnlyList<BackupAlert>? alerts = null, IReadOnlyList<BackupCustomField>? fields = null,
        string status = "active", int? interval = null, string currency = "USD") =>
        new(name, null, 10m, null, currency, status, false, interval, fields ?? [], [], null,
            urls ?? (url is null ? [] : [Url(url)]), history ?? [], alerts ?? []);

    private static BackupAlert Alert(string condition = "below", decimal target = 5m, string currency = "USD") =>
        new(condition, target, 0m, currency, true, null, 0);

    private static BackupStore Store(string id, string domains = "[\"a.test\"]", string selectors = Selectors,
        string? currencyOverride = null, bool autoCreated = false, string locale = "en-US") =>
        new(id, "Store", domains, selectors, locale, false, currencyOverride, null, null, null, autoCreated);

    private static BackupBundle Bundle(IReadOnlyList<BackupProduct>? products = null, IReadOnlyList<BackupTag>? tags = null,
        IReadOnlyList<BackupComparisonGroup>? groups = null, IReadOnlyList<BackupStore>? stores = null,
        IReadOnlyList<BackupBasket>? baskets = null) =>
        new("ophi-backup", 1, DateTime.UtcNow, [], new BackupSettings(false, null, null, null, null, null, true, null),
            tags ?? [], groups ?? [], stores ?? [], products ?? [], null, baskets);

    private async Task<ImportBackup.Response> ImportAsync(BackupBundle bundle)
    {
        var result = await new ImportBackup.Handler(_db, Options.Create(new AlertSettings()), NullLogger<ImportBackup.Handler>.Instance)
            .Handle(new ImportBackup.Command(bundle) { UserId = _userId }, TestContext.Current.CancellationToken);
        _db.ChangeTracker.Clear();
        return result;
    }

    [Fact]
    public async Task Import_NullElementsInEveryList_SkipsThemWithWarnings()
    {
        var product = Product(urls: [null!, Url("https://shop.test/n")], history: [null!], alerts: [null!], fields: [null!]);

        var result = await ImportAsync(Bundle([null!, product], [null!], [null!], [null!], [null!]));

        result.ProductsAdded.Should().Be(1);
        result.Warnings.Should().NotBeEmpty();
    }

    [Fact]
    public async Task Import_InvalidTagsAndGroups_SkipsOnlyThose()
    {
        var result = await ImportAsync(Bundle(
            tags:
            [
                new(Guid.NewGuid(), "nul\0", "#112233", 0),
                new(Guid.NewGuid(), "no-colour", null!, 0),
                new(Guid.NewGuid(), "bad-colour", "#aabbcc\n", 0)
            ],
            groups: [new(Guid.NewGuid(), "g\0", null), new(Guid.NewGuid(), "ok", "d\0")]));

        result.TagsAdded.Should().Be(2);
        result.ComparisonGroupsAdded.Should().Be(0);
        (await _db.Tags.Select(t => t.Color).Distinct().ToListAsync(TestContext.Current.CancellationToken))
            .Should().Equal("#3B82F6");
    }

    [Fact]
    public async Task Import_InvalidStores_AreSkippedAndSkeletonsKept()
    {
        var result = await ImportAsync(Bundle(stores:
        [
            Store("good"),
            Store("bad-domains", domains: "nonsense"),
            Store("no-domains", domains: "[]"),
            Store("bad-selectors", selectors: "[1]"),
            Store("empty-selectors", selectors: """{"PriceSelectors":[],"NameSelectors":["h1"],"ImageSelectors":["img"]}"""),
            Store("bad-currency", currencyOverride: "12"),
            Store("bad-locale", locale: "!!"),
            Store("amazon", domains: "[]", selectors: "{}", autoCreated: true),
            Store("auto-x", selectors: """{"PriceSelectors":[".p"],"NameSelectors":[],"ImageSelectors":[]}""", autoCreated: true)
        ]));

        (await _db.StoreConfigurations.Select(s => s.StoreId).ToListAsync(TestContext.Current.CancellationToken))
            .Should().BeEquivalentTo("good", "amazon", "auto-x");
        result.Warnings.Should().HaveCountGreaterThanOrEqualTo(6);
    }

    [Fact]
    public async Task Import_ValuesTheColumnsCannotHold_SkipsTheItem()
    {
        var at = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);
        var product = Product(
            history: [new(null, TooBig, "USD", at), new(null, 0.001m, "USD", at), new(null, 3m, "U1", at), new(null, 3m, "USD", at)],
            alerts: [Alert(target: TooBig), Alert("77"), Alert("percentDrop", 100m), Alert(currency: "???"), Alert()],
            fields: [new("ok", "v"), new("ok", "dup"), new("nul", "\0"), new(null!, "x")],
            interval: 5);

        var result = await ImportAsync(Bundle(
            [product, Product("n\0ul", "https://shop.test/nul"), Product("cur", "https://shop.test/cur", currency: "??")]));

        result.ProductsAdded.Should().Be(1);
        result.PricePointsAdded.Should().Be(1);
        result.AlertsAdded.Should().Be(1);
        var stored = await _db.Products.SingleAsync(TestContext.Current.CancellationToken);
        stored.CheckIntervalMinutes.Should().BeNull();
        stored.CustomFields.Select(f => f.Name).Should().Equal("ok");
        result.Warnings.Should().Contain(w => w.Contains("price point", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Import_ProductWithoutUrl_IsRestoredOnceAndNotAgain()
    {
        var bundle = Bundle([Product("Manual", url: null, status: "error")]);

        var first = await ImportAsync(bundle);
        var second = await ImportAsync(bundle);

        first.ProductsAdded.Should().Be(1);
        second.ProductsAdded.Should().Be(0);
        second.ProductsSkipped.Should().Be(1);
        (await _db.Products.SingleAsync(TestContext.Current.CancellationToken)).Status.Should().Be(ProductStatus.Active);
    }

    [Theory]
    [InlineData("networkError", ProductStatus.Error, ScrapeErrorCategory.NetworkError)]
    [InlineData(null, ProductStatus.Active, null)]
    [InlineData("77", ProductStatus.Active, null)]
    public async Task Import_ErroredProduct_KeepsErrorOnlyWithAKnownCategory(
        string? category, ProductStatus expectedStatus, ScrapeErrorCategory? expectedCategory)
    {
        await ImportAsync(Bundle([Product(urls: [Url("https://shop.test/e", category)], status: "error")]));

        var product = await _db.Products.Include(p => p.ProductUrls).SingleAsync(TestContext.Current.CancellationToken);
        product.Status.Should().Be(expectedStatus);
        var url = product.ProductUrls.Single();
        url.LastErrorCategory.Should().Be(expectedCategory);
        (url.LastError is null).Should().Be(expectedCategory is null);
    }

    [Fact]
    public async Task Import_SeveralUrls_KeepsTheFileOrder()
    {
        var urls = Enumerable.Range(0, 20).Select(i => Url($"https://shop.test/{i}")).ToList();

        await ImportAsync(Bundle([Product(urls: urls)]));

        var stored = await _db.ProductUrls.ToListAsync(TestContext.Current.CancellationToken);
        stored.OrderBy(u => u.CreatedAt).Select(u => u.Url).Should().Equal(urls.Select(u => u.Url));
        stored.Select(u => u.CreatedAt).Distinct().Should().HaveCount(urls.Count);
    }

    [Fact]
    public async Task Import_MoreHistoryThanOneBatch_SavesAllOfIt()
    {
        var at = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);
        var history = Enumerable.Range(0, 4500).Select(i => new BackupPricePoint(null, 1m, "USD", at.AddMinutes(i))).ToList();

        var result = await ImportAsync(Bundle(
            [Product("a", "https://shop.test/a", history: history, alerts: [Alert()]), Product("b", "https://shop.test/b", history: history)]));

        result.PricePointsAdded.Should().Be(9000);
        (await _db.PricePoints.CountAsync(TestContext.Current.CancellationToken)).Should().Be(9000);
        (await _db.Alerts.CountAsync(TestContext.Current.CancellationToken)).Should().Be(1);
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
        GC.SuppressFinalize(this);
    }
}
