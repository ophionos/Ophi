using FluentAssertions;
using Ophi.Domain.Entities;
using Ophi.Domain.Services;

namespace Ophi.Domain.Tests;

public class BasketHistoryTests
{
    private static readonly Guid A = Guid.NewGuid();
    private static readonly Guid B = Guid.NewGuid();
    private static readonly DateTime T0 = new(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Now = T0.AddDays(10);

    private static DateTime Day(int n) => T0.AddDays(n);

    private static BasketHistory.UrlHistory Url(string host, params (DateTime At, decimal Price)[] points) =>
        new($"https://www.{host}/p/{Guid.NewGuid():N}", points.Select(p => new BasketHistory.Price(p.At, p.Price, "EUR")).ToList(), true);

    private static BasketHistory.Item Item(Guid productId, int quantity, params BasketHistory.UrlHistory[] urls) =>
        new(productId, quantity, urls);

    private static Func<string, ShippingRate?> Rates(params (string Host, decimal Amount, decimal? FreeAbove)[] rates) =>
        host => rates.Where(r => r.Host == host)
            .Select(r => new ShippingRate { Id = Guid.NewGuid(), Host = r.Host, Amount = r.Amount, Currency = "EUR", FreeAbove = r.FreeAbove })
            .FirstOrDefault();

    private static readonly Func<string, ShippingRate?> NoRates = _ => null;

    private static IReadOnlyList<BasketHistory.Point> SeriesOf(IReadOnlyList<BasketHistory.StoreSeries> result, string host) =>
        result.Single(s => s.Host == host).Points;

    [Fact]
    public void Compute_PriceChangeOnOneItem_MovesOnlyThatHostsSeries()
    {
        var result = BasketHistory.Compute(
            [
                Item(A, 1, Url("one.example", (T0, 10m), (Day(3), 8m)), Url("two.example", (T0, 11m))),
                Item(B, 1, Url("one.example", (T0, 20m)), Url("two.example", (T0, 20m)))
            ],
            ["one.example", "two.example"], NoRates, Now);

        SeriesOf(result, "one.example").Should().Equal(
            new BasketHistory.Point(T0, 30m), new BasketHistory.Point(Day(3), 28m), new BasketHistory.Point(Now, 28m));
        SeriesOf(result, "two.example").Should().Equal(
            new BasketHistory.Point(T0, 31m), new BasketHistory.Point(Now, 31m));
    }

    [Fact]
    public void Compute_StoreGetsItsLastMissingItemLater_StartsItsSeriesThen()
    {
        var result = BasketHistory.Compute(
            [
                Item(A, 1, Url("one.example", (T0, 10m))),
                Item(B, 1, Url("one.example", (Day(4), 20m)))
            ],
            ["one.example"], NoRates, Now);

        SeriesOf(result, "one.example").Should().Equal(
            new BasketHistory.Point(Day(4), 30m), new BasketHistory.Point(Now, 30m));
    }

    [Fact]
    public void Compute_Shipping_IsAddedOncePerInstantAndFreeAboveUsesThatInstantsSubtotal()
    {
        // Subtotal 20 + 4 shipping; at day 2 the subtotal reaches the 25 threshold and shipping is free.
        var result = BasketHistory.Compute(
            [
                Item(A, 1, Url("one.example", (T0, 10m), (Day(2), 15m))),
                Item(B, 1, Url("one.example", (T0, 10m)))
            ],
            ["one.example"], Rates(("one.example", 4m, 25m)), Now);

        SeriesOf(result, "one.example").Should().Equal(
            new BasketHistory.Point(T0, 24m), new BasketHistory.Point(Day(2), 25m), new BasketHistory.Point(Now, 25m));
    }

    [Fact]
    public void Compute_Quantity_MultipliesTheItemPriceAtEveryInstant()
    {
        var result = BasketHistory.Compute(
            [Item(A, 3, Url("one.example", (T0, 10m), (Day(5), 9m)))],
            ["one.example"], NoRates, Now);

        SeriesOf(result, "one.example").Should().Equal(
            new BasketHistory.Point(T0, 30m), new BasketHistory.Point(Day(5), 27m), new BasketHistory.Point(Now, 27m));
    }

    [Fact]
    public void Compute_CheapestUrlOnAHost_IsTheItemPriceAtEachInstant()
    {
        // Two listings of one item at one host: the cheaper one at each instant counts.
        var result = BasketHistory.Compute(
            [Item(A, 1, Url("one.example", (T0, 10m)), Url("one.example", (T0, 12m), (Day(1), 7m)))],
            ["one.example"], NoRates, Now);

        SeriesOf(result, "one.example").Should().Equal(
            new BasketHistory.Point(T0, 10m), new BasketHistory.Point(Day(1), 7m), new BasketHistory.Point(Now, 7m));
    }

    [Fact]
    public void Compute_UrlNoLongerScraped_HoldsItsPriceOnlyToItsLastPoint()
    {
        // The cheap listing was paused after day 2, so from then on the store's other listing counts.
        var paused = new BasketHistory.UrlHistory("https://www.one.example/p/cheap",
            [new BasketHistory.Price(T0, 5m, "EUR"), new BasketHistory.Price(Day(2), 6m, "EUR")], ReachesNow: false);
        var result = BasketHistory.Compute(
            [Item(A, 1, paused, Url("one.example", (T0, 10m)))],
            ["one.example"], NoRates, Now);

        SeriesOf(result, "one.example").Should().Equal(
            new BasketHistory.Point(T0, 5m), new BasketHistory.Point(Day(2), 6m),
            new BasketHistory.Point(Day(2).AddTicks(1), 10m), new BasketHistory.Point(Now, 10m));
    }

    [Fact]
    public void Compute_OnlyTheRequestedHosts_InTheirOrder()
    {
        var result = BasketHistory.Compute(
            [Item(A, 1, Url("one.example", (T0, 10m)), Url("two.example", (T0, 9m)), Url("three.example", (T0, 8m)))],
            ["two.example", "one.example"], NoRates, Now);

        result.Select(s => (s.Host, s.Currency)).Should().Equal(("two.example", "EUR"), ("one.example", "EUR"));
    }

    // The definition of the history, one full basket calculation for each instant. Too slow to ship;
    // the real one must give the same answer.
    private static List<BasketHistory.StoreSeries> Reference(IReadOnlyList<BasketHistory.Item> items,
        IReadOnlyList<string> hosts, Func<string, ShippingRate?> rateFor, DateTime now)
    {
        static BasketHistory.Price? HeldAt(BasketHistory.UrlHistory url, DateTime at) =>
            !url.ReachesNow && url.Points.Count > 0 && at > url.Points[^1].At
                ? null
                : url.Points.Where(p => p.At <= at).Cast<BasketHistory.Price?>().LastOrDefault();

        var urls = items.SelectMany(i => i.Urls).ToList();
        var instants = urls.SelectMany(u => u.Points.Select(p => p.At))
            .Concat(urls.Where(u => !u.ReachesNow && u.Points.Count > 0).Select(u => u.Points[^1].At.AddTicks(1)))
            .Append(now).Where(at => at <= now).Distinct().Order().ToList();
        var totals = instants.SelectMany(at => BasketTotals.Compute(
                items.Select(i => new BasketTotals.Item(i.ProductId, i.Quantity, i.Urls
                    .Select(u => (u.Url, Held: HeldAt(u, at)))
                    .Where(u => u.Held != null)
                    .Select(u => new ProductUrl { Url = u.Url, CurrentPrice = u.Held!.Value.Amount, Currency = u.Held.Value.Currency })
                    .ToList())).ToList(), rateFor).Stores
                .Where(s => s is { Complete: true, Total: not null })
                .Select(s => (s.Host, Currency: s.Currency!, Point: new BasketHistory.Point(at, s.Total!.Value))))
            .ToLookup(t => t.Host);

        return hosts.Where(h => totals[h].Any()).Select(h =>
        {
            var currency = totals[h].Last().Currency;
            var points = totals[h].Where(t => t.Currency == currency).Select(t => t.Point).ToList();
            return new BasketHistory.StoreSeries(h, currency,
                points.Where((p, i) => i == 0 || i == points.Count - 1 || p.Total != points[i - 1].Total).ToList());
        }).ToList();
    }

    [Fact]
    public void Compute_RandomBaskets_MatchesAFullCalculationAtEveryInstant()
    {
        var end = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var withPoints = 0;
        for (var seed = 0; seed < 400; seed++)
        {
            var random = new Random(seed);
            string[] hosts = ["one.example", "two.example", "three.example"];
            // Few distinct prices, times and currencies, so ties, repeats and mixed currencies are common.
            // Some prices lie after the end.
            var items = Enumerable.Range(0, random.Next(0, 4)).Select(_ => new BasketHistory.Item(
                Guid.NewGuid(), random.Next(1, 4),
                Enumerable.Range(0, random.Next(1, 5)).Select(n => new BasketHistory.UrlHistory(
                    $"https://www.{hosts[random.Next(3)]}/{n}",
                    Enumerable.Range(0, random.Next(0, 8))
                        .Select(_ => new BasketHistory.Price(end.AddHours(random.Next(-40, 3)), random.Next(1, 6),
                            random.Next(8) switch { 0 => "USD", 1 => "eur", _ => "EUR" }))
                        .OrderBy(p => p.At).ToList(),
                    random.Next(4) > 0)).ToList())).ToList();
            ShippingRate? RateFor(string host) => host == "one.example"
                ? new ShippingRate { Host = host, Amount = 3m, Currency = "EUR", FreeAbove = 8m }
                : null;

            var actual = BasketHistory.Compute(items, hosts, RateFor, end);

            withPoints += actual.Count;
            actual.Should().BeEquivalentTo(Reference(items, hosts, RateFor, end), o => o.WithStrictOrdering(), "seed {0}", seed);
        }

        withPoints.Should().BeGreaterThan(200, "otherwise the comparison proves little");
    }

    [Fact]
    public void Compute_YearOfDailyChangesInALargeBasket_StaysCheap()
    {
        // 150 URLs with 54,750 changes. Rebuilding the whole basket at each change allocated 14 GB and took 17 s.
        var end = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var random = new Random(1);
        var items = Enumerable.Range(0, 50).Select(i => new BasketHistory.Item(Guid.NewGuid(), 1,
            Enumerable.Range(1, 3).Select(s => new BasketHistory.UrlHistory($"https://shop{s}.example/{i}",
                Enumerable.Range(0, 365)
                    .Select(_ => new BasketHistory.Price(end.AddDays(-random.NextDouble() * 365), random.Next(4000, 6000) / 100m, "EUR"))
                    .OrderBy(p => p.At).ToList(), true)).ToList())).ToList();

        var before = GC.GetAllocatedBytesForCurrentThread();
        var series = BasketHistory.Compute(items, ["shop1.example", "shop2.example", "shop3.example"], _ => null, end);
        var megabytes = (GC.GetAllocatedBytesForCurrentThread() - before) / 1024 / 1024;

        series.Should().HaveCount(3);
        megabytes.Should().BeLessThan(1000);
    }
}
