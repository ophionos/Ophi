using Ophi.Domain.Entities;

namespace Ophi.Domain.Services;

/// <summary>
/// The basket total per store over time (#150). At each instant where some URL's price changes, each
/// URL holds its last price, and <see cref="BasketTotals"/> prices the store from those held prices —
/// so the store, completeness, shipping and currency rules are the live ones. Shipping uses the
/// current rate: rates are not versioned. Out-of-stock periods are not in the price history, so a
/// URL that is still scraped holds its price through them.
/// </summary>
public static class BasketHistory
{
    public readonly record struct Price(DateTime At, decimal Amount, string Currency);

    /// <summary>
    /// One URL's prices in time order: the price held at the window start, then its changes.
    /// <paramref name="ReachesNow"/> is false for a URL that is no longer scraped (paused or out of
    /// stock); it then holds its last price only up to that point, the rule of the product history.
    /// </summary>
    public sealed record UrlHistory(string Url, IReadOnlyList<Price> Points, bool ReachesNow);

    public sealed record Item(Guid ProductId, int Quantity, IReadOnlyList<UrlHistory> Urls);

    public readonly record struct Point(DateTime At, decimal Total);

    public sealed record StoreSeries(string Host, string Currency, IReadOnlyList<Point> Points);

    /// <summary>
    /// One series per host in <paramref name="hosts"/>, in that order. A series has a point at each
    /// instant where the store is complete and has a total, in the currency it has at the end; a
    /// point is left out when the total did not change, except the last one, at <paramref name="now"/>.
    /// </summary>
    public static IReadOnlyList<StoreSeries> Compute(IReadOnlyList<Item> items, IReadOnlyList<string> hosts,
        Func<string, ShippingRate?> rateFor, DateTime now)
    {
        var basket = items.Select(i => new BasketTotals.Item(i.ProductId, i.Quantity, [])).ToList();
        var urls = items
            .SelectMany(i => i.Urls.Select(u => (i.ProductId, Host: SiteHost.Of(u.Url), History: u)))
            .ToList();

        // Every change of a held price, in time order: a new price, or null where a URL that is no longer
        // scraped lets go of its last one. OrderBy is stable, so of two prices at one instant the later wins.
        var changes = urls
            .SelectMany((u, index) => u.History.Points
                .Select(p => (p.At, Url: index, Price: (Price?)p))
                .Concat(!u.History.ReachesNow && u.History.Points.Count > 0
                    ? [(u.History.Points[^1].At.AddTicks(1), index, null)]
                    : []))
            .Where(c => c.At <= now)
            .OrderBy(c => c.At)
            .ToList();

        // One pass over the changes. A change moves only its own store, so only that one is priced again.
        var stores = hosts.ToDictionary(h => h, _ => new StoreState(), StringComparer.Ordinal);
        var touched = new HashSet<string>(StringComparer.Ordinal);
        DateTime? previous = null;
        for (var i = 0; i < changes.Count;)
        {
            var at = changes[i].At;
            touched.Clear();
            for (; i < changes.Count && changes[i].At == at; i++)
            {
                var (productId, host, _) = urls[changes[i].Url];
                if (host is null || !stores.TryGetValue(host, out var store)) continue;
                touched.Add(host);
                if (changes[i].Price is { } price)
                    store.Offers[changes[i].Url] = new BasketTotals.Offer(productId, host, price.Amount, price.Currency.ToUpperInvariant());
                else
                    store.Offers.Remove(changes[i].Url);
            }

            foreach (var host in touched)
            {
                var store = stores[host];
                // The total held until here. Compute drops it again unless it ends the series.
                if (previous is { } before) store.Record(before);
                store.Current = BasketTotals.StoreFor(host, store.Offers.Values, basket, rateFor)
                    is { Complete: true, Total: { } total, Currency: { } currency } ? (total, currency) : null;
                store.Record(at);
            }

            previous = at;
        }

        foreach (var store in stores.Values) store.Record(now);

        return hosts
            .Where(h => stores[h].Totals.Count > 0)
            .Select(h =>
            {
                var currency = stores[h].Totals[^1].Currency;
                var inCurrency = stores[h].Totals.Where(t => t.Currency == currency).ToList();
                var points = inCurrency
                    .Where((t, i) => i == 0 || i == inCurrency.Count - 1 || t.Total != inCurrency[i - 1].Total)
                    .Select(t => new Point(t.At, t.Total))
                    .ToList();
                return new StoreSeries(h, currency, points);
            })
            .ToList();
    }

    private sealed class StoreState
    {
        /// <summary>The held price of each of the store's URLs, by URL index.</summary>
        public Dictionary<int, BasketTotals.Offer> Offers { get; } = [];

        /// <summary>Null while the store is incomplete or has no total.</summary>
        public (decimal Total, string Currency)? Current { get; set; }

        public List<(DateTime At, decimal Total, string Currency)> Totals { get; } = [];

        public void Record(DateTime at)
        {
            if (Current is { } c && (Totals.Count == 0 || Totals[^1].At != at)) Totals.Add((at, c.Total, c.Currency));
        }
    }
}
