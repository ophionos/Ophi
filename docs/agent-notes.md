# Agent Notes — durable implementation knowledge

Non-derivable "why" knowledge: constraints the code can't show, rejected alternatives, and bug classes
with their guards. [CLAUDE.md](../CLAUDE.md) holds the operational rules and names the owner of each
other kind of fact. Link to owners; don't restate them here.

## Messaging & alerts

- **`CheckAlertsHandler` stamps `alert.LastTriggeredAt = now` directly**, not via `Alert.Trigger()`;
  `TriggerCount++` happens later in `SendAlertNotificationHandler`, keeping "decided to fire" separate
  from "finished firing". This is the documented exception to "mutate via entity methods".
- **Cross-worker double-fire is closed by a Postgres `xmin` concurrency token on `Alert`**, wired only
  when `Database.IsNpgsql()` so the SQLite tier is unaffected. Npgsql 10 removed
  `UseXminAsConcurrencyToken()`; the replacement is a `uint` shadow property
  (`Property<uint>("xmin").IsConcurrencyToken().ValueGeneratedOnAddOrUpdate()`), and its migration
  emits no DDL.
  - The `LastTriggeredAt` save in `CheckAlertsHandler` is the claim: on `DbUpdateConcurrencyException`
    it returns `[]` (the winner fires the whole eligible set). `SendAlertNotificationHandler` catches
    the same exception, reloads and saves again (`SaveFiringAsync`): the claim allows one event per firing, so the
    other writer is the user or a price check, and giving up lost an alert that was already in cooldown.
    Alert checks run in parallel, so the claim is the only guard.
  - A naive "two concurrent events → one notification" test passes via the cooldown without xmin
    engaging. The real proofs are `Ophi.Postgres.Tests/AlertConcurrencyTests` (deterministic
    stale-context approach).
- **Alerts are denominated: `Alert.Currency` is stamped from the product at creation, and a mismatch
  makes the alert dormant instead of firing.** `ProductPriceAggregator` can re-anchor a product onto
  another currency; without the guard a USD 80 target was compared against EUR prices and the email
  read "€75, below your €80 target".
  - `ShouldTrigger` takes `currentCurrency` as a **required** parameter so the compiler enumerates
    every caller. An optional "skip the check" default is how a call site silently opts out.
  - `PercentDrop` is exempt from the alert-vs-product guard (a percentage survives re-denomination).
    Its `Alert.Currency` is the denomination of `ReferencePrice` and follows the product.
  - The dormancy rule has one definition, `Alert.IsCurrencyMismatch`. `GetAlerts` calls the static
    because that query projects columns. Don't re-implement the comparison per read path.
  - **`PercentDrop` measures from `Alert.ReferencePrice`, the highest price since the alert was set,
    resumed or last fired** (`Alert.TrackReference`, on every check, during the cooldown too). It used to
    compare one check with the one before, so a price that slid down in small steps never fired, and a drop
    during the cooldown was lost. `PriceUpdatedEvent.OldPrice` / `OldCurrency` only raise the reference, for
    a drop on the first check after a resume; never pass them during the cooldown, or an event queued
    before the firing brings the old price back and the same drop fires twice.
  - 0 means "not known yet" (no price at creation, resumed, imported). Migration
    `RestartPercentDropReference` started existing alerts from the price of the day.
  - `GetAlerts` and `SetAlertActive` return the same row fields, because the alerts page swaps the returned
    DTO into its list.
  - Migration `AddAlertCurrency` backfills from each alert's product; the scaffolded `""` default would
    have muted every existing alert. `AlertCurrencyBackfillTests` (Postgres tier) guards it.
  - **Recovery is `RedenominateAlert`, and it requires a new target.** Reusing the old number under a
    new currency is the silent re-denomination the rule exists to catch; auto-converting needs an FX
    rate and overrides a user decision. It refuses non-dormant alerts (422 `AlertNotDormant`) so it is
    not a back-door `UpdateAlert`, and it rejects a request whose shown currency is stale (422
    `CurrencyChanged`). Go through `Alert.Redenominate`.
  - **An alert set before the product has a price adopts the first price's currency**
    (`Alert.CurrencyIsAssumed`, cleared in `CheckAlertsHandler`): nobody chose that "USD". A CSV row with
    a `currency` did choose, so it does not adopt.
  - `Alert.InStockOnly` compares against `GetBestPricedUrl(inStockOnly: true)` instead of `CurrentPrice`, for
    `TrackReference` too. An out-of-stock check emits no price event, and a restock does, so nothing else
    has to wake the alert.
  - The only other alert writer is `SetAlertActive` (the `active` flag). Resume re-checks
    `MaxAlertsPerUser` (the cap counts active alerts, so pause → create → resume would bypass it), and
    on a concurrency conflict with the checker's xmin claim it reloads and reapplies once, then 409s
    (`SetAlertActiveConcurrencyTests`).
- **Alert delivery cascade:** `SendAlertNotificationHandler` persists the in-app notification and
  alert state, then returns one message per channel: email (if the user's email switch is on),
  Discord / Telegram / Pushover / ntfy (switch on **and** recipient set), webhook (always), plus a
  `LiveUpdate` for the bell. Channel handlers retry independently. `AlertCascadePipelineTests` guards it.
  - **Deliveries retry for about four hours** (`WolverineConfig.DeliveryMessages`), as scheduled messages: the
    alert is claimed and will not fire again, and the general rules gave up after 3 to 6 minutes. A new channel
    message must be added to that list (`WorkerHostBootTests` checks the schedule) and to `FailureOf`, which
    makes the in-app notice when the last retry fails.
  - Webhooks go to every target at once; each target that failed gets its own `WebhookRetryRequested`, so the
    others are not called twice. A 4xx on that call is reported at once, not retried. `price_changed` and
    `scrape_failed` are not retried: a late one would overwrite newer data in the receiver.
  The product link in a message is `Product.GetBestPricedUrl()`, the store that has the announced price,
  not the primary (first-added) URL.
- **`PriceUpdatedEvent` has one handler, which sends one message per consumer** (`PriceUpdatedHandler`).
  Several handlers of one message share a chain and its retries: when history recording failed after the
  alert claim had committed, the retry found the alert in cooldown and it was never sent. Do not use
  `MultipleHandlerBehavior.Separated` instead: the messages are what the retries and queues attach to.
  `PriceUpdatedHandler` sends the `price_changed` webhook only when the price changed; history and alerts
  still get every check (`Alert.TrackReference`). Guard: `CrossProcessDeliveryTests`.
- **Basket alerts reuse that shape, not the product rows.** `CheckBasketAlertsHandler` runs on the
  same price update, computes totals through `BasketTotalsReader` (the
  one place that loads a basket for `BasketTotals`), and claims under the `BasketAlert` xmin token like
  `CheckAlertsHandler`. `BasketAlert.Check` picks the watched store: its `Host`, or the best complete
  store. The alert takes the watched total's currency at create (no total → 422 `NoWatchedTotal`) and
  goes dormant on a mismatch, never converted. A quantity or shipping-rate change is checked only at
  the next price event. Delivery reuses the email/Discord/push messages with `Store` set (the basket
  form); the webhook is its own event, `basket_alert_fired`, because the product `WebhookPayload`
  has no basket fields. Basket alerts have their own `MaxAlertsPerUser` count, apart from product
  alerts; create, resume and backup restore enforce it. `SetBasketAlertActive` copies the
  `SetAlertActive` retry. Guards: `BasketAlertCascadePipelineTests`, `Ophi.Postgres.Tests/BasketAlertConcurrencyTests`.
- **The durable Postgres transport is gated on connection-string PRESENCE, not `DB_PROVIDER`**
  (`WolverineConfig`). `DB_PROVIDER` defaults to postgres, so gating on it would wire the transport
  into the Testing env. Reliability is `Status=Pending` + the `DispatchPendingProductsAsync` poll, not a
  transactional outbox (a deliberate non-goal).
  - **The poll races the API publish while a first scrape is in flight**: `Status` leaves
    `Pending` only on commit, so both deliveries passed the Pending guard and scraped twice. The guard
    is the atomic `ProductUrl.InitialScrapeClaimedAt` conditional UPDATE in `ScrapeNewProductHandler`,
    with a lease (`InitialScrapeLease`) so a scrape that died mid-flight is re-run. A grace period
    fails under a queued import backlog; Wolverine dedup fails because the two publishes take
    different routes. `Ophi.Postgres.Tests/InitialScrapeClaimTests` is the proof.
- **The split API has its own message store (`wolverine_api`); only the transport queues are shared.** Every
  host on a store takes over its waiting messages. The API has no handler for the worker's, so it marked them
  handled: a worker restart lost all queued checks, alerts and delivery retries. Guard: `CrossProcessDeliveryTests`.
- **Queues are assigned in `WolverineConfig`; Wolverine ignores `[LocalQueue]` on a handler class.** Both scrape
  messages share `scraping` (3 at once, each may open a browser context); first scrapes that arrive over the
  transport run in its listener (2). Every other message has its own queue: a shared serial one let a history
  write in retry hold back the alerts.
- **A price-check message expires after 15 minutes**, the shortest interval, so a URL has at most one waiting.
- **A database outage is not a scrape failure** (`DatabaseOutage`): the first scrape gives its claim back and
  throws. Recorded as a failure, it set the product to `Error`, which nothing checks again.
- **SSE is the live-update transport; the polls stay as the `!connected` fallback.** The
  `scrape-notifications` hop is competing-consumer, which is only correct with one API replica.
  Scaling the API horizontally needs Postgres LISTEN/NOTIFY there (`WolverineConfig.ScrapeNotificationQueue`).
- **Wolverine 6 codegen: the split hosts run checked-in generated code (`TypeLoadMode.Static`).**
  Runtime Roslyn compilation cost each process several hundred MiB of native memory (#52). After
  changing a handler, its validator, or a dependency it injects, run `scripts/wolverine-codegen.sh` and
  commit `src/Ophi.{Api,Worker}/Internal/Generated`. Stale code still compiles and every test still
  passes (test hosts run `Dynamic`; generated code inlines DI construction and the validator step), so
  CI regenerates and fails on a diff. Embedded (`ENABLE_WORKER`) also discovers the worker assembly,
  so its handler set differs from SplitApi's; it stays `Dynamic`, which is why the API keeps
  `WolverineFx.RuntimeCompilation` and the worker does not. Each host has its own `GeneratedNamespace`:
  the API references `Ophi.Worker`, and the default namespace would clash. `ServiceLocationPolicy.AlwaysAllowed`
  is required on both hosts because EF Core's scoped `DbContextOptions<OphiDbContext>` lambda can't be
  inlined. Narrow opt-ins (`AlwaysUseServiceLocationFor<...>`) do NOT clear it; the only real escape is
  `IDbContextFactory` everywhere (not worth it).
  - **`WorkerHostBootTests` and `ApiHostBootTests` are the guards.** They boot the split hosts in
    `Static` mode with the production `ApplicationAssembly` and call `FindInvoker` per handler, which
    attaches the generated executor (bootstrapping alone doesn't). Unit tests can never catch this
    class: handlers are static methods that tests call directly.
  - `FindInvoker` returns a `NoHandlerExecutor` sentinel, not null, for an unhandled message. Assert
    against the sentinel; "not null" is vacuous.
- **Retry rules sit on the worker's handler chains (`WorkerHandlerPolicy`), never on `opts.Policies`.**
  Cooldown retries also run inside `InvokeAsync`, so in embedded mode a global rule held a failing API
  request (a wrong password) for minutes. The same policy raises the scrape messages' execution timeout:
  Wolverine's 60 s default is shorter than one slow Playwright scrape. Keep it below `InitialScrapeLease`.
- **A scrape handler reloads the product and URL after the scrape** (`ScrapeOutcomeWriter.ReloadAsync`).
  The scrape takes up to minutes; two URLs of one product run in parallel, and with the values read before
  it both reported the same drop. A forced retry keeps the user's product name and sets `Error` only when
  no other URL still works, because the dispatcher checks only `Active` products.
- **Cancellation deliberately escapes the scrape handlers into the catch-all retry rule — do not give
  it a `Requeue()` policy.** A host shutdown surfaces as `OperationCanceledException`, not a scrape
  failure (which would count toward auto-pause). `Requeue()` retries immediately, burning every attempt
  against a cancelled token and dead-lettering the check. The catch-all `RetryWithCooldown` never
  elapses in a dying process, and `UseDurableLocalQueues` recovers the envelope on restart. Cost: one
  error log per in-flight scrape per restart. Accepted.
  - Every catch-all on the path must let it through. `ScrapingService` calls
    `ThrowIfCancellationRequested()` first in both catch-alls (an `HttpClient` timeout also throws
    `TaskCanceledException`, but with the token not cancelled it stays a Network failure), and
    `ScrapeNewProductHandler` filters `when (ex is not OperationCanceledException)`.
- **Native AOT was evaluated and rejected** (EF Core AOT is experimental; the dynamic `.Where(...)`
  composition in `GetProducts` and migrations are unsupported).

## Pricing & aggregation invariants

- **Exchange rates are display-only, and that is structural.** `ExchangeRate` rows (ECB, fetched by
  `ExchangeRateRefresher` only while some user has `DisplayCurrency` set) are read by one backend path,
  `GET /api/v1/fx-rates`; conversion happens only in the frontend (`#lib/utils/fx.ts`, `ConvertedPrice`).
  Never feed rates into `ProductPriceAggregator`, alert checks, comparisons or stored prices: targets
  are denominated on purpose, and a converted MIN would pick a "cheapest" store off a mid-market rate
  the user never pays. A currency the ECB doesn't publish gets no conversion, never a guess.
- **Shipping is keyed by normalized host and never converted: `LandedPrice` is the one owner; a rate in
  another currency makes the landed price unknown.**
  A product's landed price is the MIN over the URLs the aggregator uses (not paused, priced, product
  currency), so it can come from a dearer URL with free shipping; it is derived per read, never stored,
  and alerts and history stay on the scraped price.
- **Basket totals have one owner, `BasketTotals`.** A store is a site (the shipping key), not a
  `StoreId`. Only live URLs count (not paused, not out of stock, priced), so it differs from the
  aggregator, which keeps out-of-stock URLs. Shipping is charged once per site on the site subtotal.
  An incomplete site is never best, and a site with mixed currencies has no total. The split takes
  each item's cheapest URL in the dominant currency; it does not search store combinations.
  The basket history (`BasketHistory`) does not copy these rules: it goes through the price changes
  once and calls `BasketTotals.StoreFor` for the store that changed, not for the whole basket (that took 17 s
  for a year of a 50-item basket). Guard: `BasketHistoryTests` compares it with the full calculation. It uses the current shipping rate,
  because rates are not versioned.
- **A price must be > 0, enforced at the parser boundary.** `PriceParser` keeps a leading minus, so
  `-$15.00` (a discount element) parses to `-15.00` and `$0.00` placeholders to zero; downstream, a
  non-positive value won the MIN, became history, and fired every "below" alert. Every
  `ScrapingResult.Price` originates in `PriceParser`, so the single `AsPrice` guard covers all routes,
  and returning null makes callers try the next selector. Do NOT relax to `>= 0`. The anomaly
  detector is no backstop: at `SuspiciousCount == 1` it warns but persists. The imports bypass the
  parser, so they check it themselves: a CSV `target_price` ≤ 0 is a line error, and a backup price
  ≤ 0 is restored as null.
- **`CurrencyDetector`: "$", "kr", "¥", "Rs" and a bare number take the currency of the site's country domain**;
  an unambiguous symbol or ISO code, page metadata and `CurrencyOverride` win over it. Prices from before a
  currency was known are stored as USD. `ScrapeOutcomeWriter.CorrectCurrencyLabelAsync` relabels the URL, its
  history and the alerts, but only when `MislabelledCurrency` proves the label wrong (same number, currency far
  from the dollar). EUR, GBP, CHF, CAD and AUD cannot be proven, so those alerts go dormant as usual.
  Basket alerts follow in `CorrectBasketAlertsAsync`, only when every priced URL they cover (the store's,
  or all for the best store) has the new currency. It runs after the save, so that of two products corrected
  at the same time the later one sees both.
- **JSON-LD stock is judged per product: out of stock only when every offer is** (`JsonPathExtractor.IsOutOfStock`).
  One sold-out size used to block the price. Do not scan every `availability` on the page for "any in stock":
  a related product would then hide that this one is sold out.
- **An element with several different amounts has no price.** `PriceParser` reads each amount as a token and
  returns null when they differ ("$35 $25"), so the next selector is tried. Stripping everything but digits
  and separators joined them into 3525, and read "Rs. 499" as 0.499.
- **A lone dot before three digits is thousands in a currency whose shops group with dots** (`DotGroupingCurrencies`):
  "1.299 €" was read as €1.30 and fired every "below" alert. JSON-LD is exempt, because schema.org prices have a
  decimal point ("499.000"); there only the store's `PriceLocale` can say otherwise. A separator before any other
  number of digits (not three) is a decimal point in every locale.
- **Prices are rounded to the two decimals of the column in `PriceParser.AsPrice`.** An unrounded 82.6446 never equals
  the stored 82.64, so every check looked like a price change.
- **Never turn a `double` into a money `decimal`.** From .NET 11, `(decimal)499.9` is the exact binary
  value `499.8999999999999772…`, not `499.9`. Prices reach `decimal` only through strings
  (`PriceParser`, `JsonValue.ToString()`). Test data from `[InlineData]` doubles goes through a
  round-trip string (`PriceParserTests.Dec`).
- **`ProductPriceAggregator.ApplyAggregate` compares only within the product's currency.** EUR 95
  beats USD 100 numerically while costing more. When no URL matches, the product re-anchors onto the
  **dominant** currency (most URLs, ties by code) and takes the MIN within it. Any fallback must
  choose a currency before comparing two decimals. `ProductPriceAggregator.DominantCurrency` is the
  one implementation. A comparison group's best price comes only from
  `ProductPriceAggregator.CheapestInDominantCurrency`: it drops unpriced members before it chooses
  the currency, and it breaks equal prices on the id. Both `GetComparisonGroup` and the list card
  (`GetComparisonGroups`) call it, so the two pages name the same product. The comparison
  page names that product neutrally ("Cheapest in this group"), with no "Winner" or savings figure:
  a group can be a wishlist of different products, where the cheapest saves nothing on the others.
  - **Read paths obey the same rule.** History may hold other currencies (a URL that changed
    currency, a re-anchor), so the at-lowest flag, the product statistics, the sparklines and the
    comparison history filter price points to the product's (or URL's) currency. A sparkline point is the price at the end of the day.
    The product page's best-price highlight (`#lib/utils/bestPrice.ts`) also skips paused URLs.
  - **A re-anchor clears `PreviousPrice`.** It has no currency of its own, so a USD baseline next to a
    EUR price showed USD 100 → EUR 92 as an 8 % drop (dashboard, price-drop filter, webhook `OldPrice`).
    The frontend already renders a null `previousPrice` as "no change".
- **Every read of price history goes through `PriceSeriesLoader`** (or `GetPriceHistory`, for the product
  chart). It adds the price each URL held when the window opened; the rows inside the window alone showed a
  product with a stable price as having no history, and a rise as the lowest price.
- **A history series covers only the time its price is known** (`GetPriceHistory`). History is
  change-only (`RecordPriceHistoryHandler` skips an unchanged price), so a series is: the price held
  before the window, drawn from the window start; the changes in the window; and the last price at
  now while the URL is scraped (not paused, not out of stock; suspicious counts as scraped). A URL
  first scraped inside the window starts at its first point, never earlier. A paused or out-of-stock
  URL with no point in the window draws nothing. Statistics leave out the point at now. The charts
  (`PriceChart`, `ComparisonChart`) plot `{x, y}` on a linear axis in epoch ms with one tick per local
  midnight (`alignTimeSeries`, `timeAxis` in `#lib/utils/chart.ts`; there is no date adapter for the
  `time` scale) and draw `stepped: 'before'` (Chart.js `'after'` draws the vertical at the previous point, so each
  change showed at the time of the scrape before it). `GetComparisonGroup` adds no point at now, so
  `ComparisonChart` holds each last price to the axis end (`holdToEnd`). A category axis spaced points by index, so a scrape at
  00:00:07 sat a full slot after the day before and repeated that day's label.
- **Only an unpriced product or URL adopts a scraped currency outside the aggregator**
  (`Product.AdoptCurrencyWhileUnpriced`, `ProductUrl.MarkOutOfStock(now, currency)`). The out-of-stock
  path keeps the last price, so it must keep that price's currency: the forced retry reaches priced
  products, and relabelling USD 50 as EUR 50 also flipped every alert's dormancy.
- **Paused URLs never contribute to the product price** — their price is frozen. Every aggregation
  site filters them out, and both auto-pauses in `CheckProductPriceHandler` re-aggregate without the
  paused URL; otherwise its price held the MIN until a sibling's next scrape, or forever on a
  single-URL product (which now shows no price). No `PriceUpdatedEvent` follows a pause.
  - **`Resume()` drops a paused URL's price**, so the frozen number cannot rejoin the MIN before a scrape works.
- **The price on another page is not stored** (`ScrapeHealthAnalyzer`, `WrongPage`: a redirect or a soft 404). It is the
  first card on the home page, and it fired alerts. A price anomaly on the right page is stored and flagged, as it can be a real sale.
- **A scrape outcome is applied under a lock on the product row** (`ScrapeOutcomeWriter.LockProductAsync`, taken after the
  scrape). Two URLs of one product otherwise each aggregate over the other's old price, and the last save keeps the wrong
  MIN. `SaveAsync` commits; do it before any network call. Guard: `SiblingUrlConcurrencyTests`.
- **`RemoveProductUrl` must go through the aggregator.** Direct assignment left `Currency` pointing at
  the removed URL and skipped the `PreviousPrice` capture. `ApplyAggregate` no-ops on an empty set (a
  scrape that found nothing must not clobber a price); a caller passing the complete live set after a
  URL left it uses `ApplyLiveAggregate`, which clears the price on an empty set.
- **`ProductUrl.FailureNotified` latches the max-failures notification per streak.** The check is
  `FailureCount >= maxFailures && !FailureNotified`; `==` skipped the notification forever once a user
  lowered `AutoPauseAfterFailures` below a URL's count. Cleared by `RecordSuccessfulScrape`,
  `MarkOutOfStock` and `Resume`. The webhook dispatch reuses the same computed decision.
  - **`MarkAsError` must NOT be gated on the latch.** Status is idempotent state: reconcile it on every
    at-threshold failing check; notify once.
- **`HasPriceAnomaly` is per-URL; the `Product` flag is derived** (excluding paused URLs). Assigning
  the product flag from one scrape erased a sibling URL's anomaly. `ProductUrl.ContributesPriceAnomaly`
  is the rule; recompute after the last status change of the operation, or an auto-pause in the same
  scrape leaves the flag set.

## One owner, because duplicates drift

- **`ScrapeHelpers` owns logic both scraping services need.** Duplicated regex caches diverged (only
  one had the 5 s match timeout), so a backtracking user regex could pin a worker thread on
  JS-required stores. `ScrapeHealthAnalyzer` in `Ophi.Worker` reaches `ScrapeHelpers` through
  `InternalsVisibleTo` rather than keep its own copy. The cache is bounded (`MaxCachedRegexes`, then
  cleared), because every edited store config would otherwise keep its old compiled patterns.
  `NormalizeImageUrl` resolves with `Uri(base, src)`; the hand-built version dropped the port and
  forced `https` on protocol-relative images.
- **`Features/Stores/StoreSelectorDto.cs` owns the store-config rules** for CreateStore, UpdateStore
  and ImportStore (`StoreSelectorDtoValidator`, `StoreRuleExtensions`). The three copies had drifted:
  ImportStore never checked `CurrencyOverride`. Child errors keep the `Selectors.*` paths the
  frontend keys on.
- **A bad store row must not break the account.** `CombinedStoreConfigProvider` ignores a row with unreadable
  JSON, and merges a row without domains and price selectors that carries a built-in id (affiliate only) into
  that built-in (`IsBuiltIn` stays true, `EntityId` is the row's).
- **`ProductUrlKey` decides "same product URL"; `TrackedUrlIndex` is the only duplicate check.**
  AddProduct, AddProductUrl, both imports and `GET /products/lookup` go through it. The key is
  computed in memory and never stored: the stored URL stays as given, because scraping and the
  redirect check in `ScrapeHealthAnalyzer` compare that string, and existing rows match with no
  backfill. Strip only parameters **known** to be tracking (Amazon-only keys only on Amazon hosts):
  stores pick the variant or SKU by query parameter (`variant`, Amazon `th`/`psc`/`smid`), and
  dropping one tracks another price. The `(ProductId, Url)` unique index stays exact-string; it only
  backs the race.
  A check that decides an insert calls `TrackedUrlIndex.LockAsync` first (a per-user Postgres advisory
  lock), or two parallel requests both pass; commit before publishing the scrape.
- **`ScrapeHelpers.NormalizeHost` is the only host comparison.** A raw `Uri.Host` comparison read an
  apex ↔ `www.` redirect as a domain change, climbed `SuspiciousCount`, and auto-paused healthy URLs.
- **`AntiBotSignals` is the only definition of a challenge page.** Challenges arrive as HTTP 200, so
  without it they surface as `ParseError` and blame our parser. Match **exact title / whole URL path,
  never substring** — a false positive strands a working product. Each signal must fire independently
  on both the HTTP and Playwright paths, and **every fetch-and-parse entry point must call
  `ScrapingService.DetectChallenge`** (including `ScrapeWithConfigAsync`, behind `TestStore`).
- **Geo gates are not anti-bot; don't reuse `AntiBot` for them.** Add a geo category only for a signal
  observed on the product page itself — the scraper requests only that URL, never a homepage.
- **An `AntiBot` or `NotFound` failure at the threshold pauses the URL, not just the product.** A removed page kept its
  last price in the product MIN for ever (alerts at a price nobody asks, linking to a dead page). `MarkAsError` fires
  only when every URL is at the threshold, and the dispatcher filters on product status, so a blocked
  URL beside a healthy sibling was re-scraped (for `RequiresJavaScript`, a Chromium launch) every
  cycle. Strictly category-gated — `RateLimited`/`NetworkError`/`ServerError` can clear on their own.
  The pause consumes the failure latch so the user gets the pause notification, and `Resume()` is
  the way back.
- **An outage must not stop a product for good.** The dispatcher checks `Error` products too when the URL's
  last failure was `NetworkError` or `ServerError` (`ProductUrl.FailedTemporarily`, restated in its SQL), and the
  first scrape that works sets the product back to `Active`. Before, about three hours offline ended all tracking
  until each product was retried by hand. Other failures still wait for the user. The browser path must therefore
  report an unreachable page as `NetworkError`, not `Unknown`.
- **A failing URL backs off: `ProductUrl.BackoffUntil`** (2h from the second failure in a row,
  doubling, capped at 24h). `ConsecutiveFailures` drives it, not `FailureCount`, because 429s never
  spend the auto-pause budget and were otherwise retried at the normal interval forever. The
  dispatcher filters it, the check interval and the cache TTL **in SQL, before the `Take`**: a URL that is
  not due is not re-stamped, stays the oldest, and enough of them starve every due URL. Every streak end clears it
  (success, out-of-stock, `Resume()`, so also the manual retry).
- **`ProductAttention` owns "does this product need the user"; `AlertProximity` owns "near target".**
  The list row (`attention`, `closestAlert`), the `needsAction`/`nearTarget` filters and their counts
  all read them, so a chip's number always equals its rows. EF cannot translate the C# method, so
  each class also has an `Expression` that restates it; the domain tests run both over the same cases
  — change them together. The rule reads `ProductUrl.LastErrorCategory`, stored with every failure,
  never a parse of `LastError`. A null category (a row from before the column) counts as generic
  failing; `RateLimited` never needs the user. Near is within `NearFraction` (5 %) of an active
  below/above target in the product's currency, compared upper-cased because Postgres text compare
  is case-sensitive.
- **The watchlist's "at lowest" and its range bar share one 90-day window** (`GetProducts.RangeDays`,
  `AtRealLow`). The range includes the current price and the flag is `<=`, so a product in the
  "at their 90-day low" chip always sits at the left end of its bar. The sparkline is 30 days.
  The list has no silent favourites pin: favourites first is the explicit `sortBy=favourites`.
- **Read "the price held at T" as the last point before T, one index lookup per URL** (`GetProducts.AtRealLow`,
  `PriceSeriesLoader`). "No later point before T" gives the same rows but is quadratic in the history: the
  watchlist took 9 s with 300 products and two years of prices. In a filter use a scalar
  `OrderByDescending(…).Select(…).FirstOrDefault()`; `SelectMany(… Take(1))` becomes a `ROW_NUMBER` over the whole table.
  Filter the lookup by `ProductUrlId` alone: adding `ProductId` makes Postgres BitmapAnd two indexes and sort.
  The compose database runs with `jit=off`, because Postgres overestimates these queries and compiled each for ~700 ms.
- **"Old price" reads `ProductUrl.LastSucceededAt`, never `LastCheckedAt`.** A failed check moves
  `LastCheckedAt`, and price points are written only when the price changes, so neither tells when a
  price was last read. Only `RecordSuccessfulScrape` sets it; the migration backfilled it from
  `LastCheckedAt` where the URL had a price and no error. A null value is never shown as old.
- **JSON-LD matches must be scalars.** Stringifying `"price": [10,20]` produced `10,20`, which the
  European-comma heuristic read as 10.20. `JsonPathExtractor.MatchesInBlock` skips non-`JsonValue`
  matches.
- **Generic price order: meta/`itemprop`, then the JSON-LD Product offer, then broad CSS.** The
  `jsonld:product-price` entry in a price selector list reads `ExtractProductOfferPrices` (Product
  nodes only; a bare `$..offers.price` also hits related-product `ItemList`s). `PriceJsonPaths` still
  run after every CSS selector, so they cannot rank JSON-LD ahead of `.price`. The generic config also
  sets `ExcludeRelatedProducts`; store configs do not, as their selectors target that store's markup.
  A URL's stored selector that is in `CommonSelectors.PriceSelectors` is not put first
  (`ScrapeHelpers.PriceSelectorsWith`); it only pinned the old order (#136).
- **`AlertTargetFormatter` owns the amount-vs-percent rendering of `Alert.TargetPrice`.** The value
  is a percentage for `PercentDrop`; templates that decided for themselves sent "Your Target: USD 20.00"
  for a 20 % drop. `Condition` rides the `SendAlert*Requested` messages as a trailing nullable (null →
  amount, the old rendering, for in-flight messages). The Discord field is "Target", not "Target Price".

## Postgres-only failure classes (SQLite tests are false-green)

`Ophi.Postgres.Tests` uses `POSTGRES_TEST_CONNECTION` (an admin connection; it creates and drops its
own `ophi_test_{guid}` DB) or else Testcontainers. With neither it fails rather than skips, so a
missing Postgres can't silently drop provider coverage. Known classes:

- **varchar overflow rolls back the save and poisons the message.** `Notification.Title` is
  `varchar(200)` but product names run longer; every title goes through `Notification.BuildTitle`.
  Any bounded column written from a longer source field is this class. API input is bounded by the
  same numbers: the EF configurations expose them as `public const` (`StoreConfigurationConfiguration`,
  `ProductConfiguration`, `ProductUrlConfiguration`, `TagConfiguration`) and validators read those. A
  JSON column is measured on the exact serialized string (`StoreValidationHelper.Serialize*`), not
  field by field. A batch save (`ImportProducts`) rejects the oversized row, not the whole file.
- **NULL sorts first on `DESC` in Postgres, last in SQLite.** Order by `value == null` first.
- **The trigram index must match EF's emitted cast.** EF emits `lower(("Url")::text)`; an index on
  `lower("Url")` is ignored. `IX_ProductUrls_Url_trgm` is raw SQL kept out of the EF model (SQLite has
  no pg_trgm). Verify with `query.ToQueryString()`, never a hand-written predicate.
- **EXPLAIN-based tests need steady-state GIN:** `VACUUM ANALYZE` each table after seeding, seed many
  users so `UserId` is selective, and EXPLAIN the exact EF SQL.
- **Search escaping:** `LikePattern.Contains(term)` with 3-arg `EF.Functions.Like(..., LikePattern.EscapeChar)`
  is portable; `ILIKE` is Npgsql-only and breaks the unit tier.
- **A C# property initializer is not a SQL column default.** Tests construct entities in .NET, so a
  migration with the wrong `defaultValue` passes while existing rows get the wrong value. Use
  `HasDefaultValue(...)` and read the generated migration. `User.EmailNotificationsEnabled` is guarded
  by a raw-SQL insert test.
- `ExecuteUpdate` paths (`ApiKeyAuthenticationHandler.TouchLastUsedAsync`, `MarkAllNotificationsRead`,
  `PriceCheckDispatcher`) bypass `BaseEntity.UpdatedAt` stamping by design.
- **Do not index `ProductUrls.LastCheckedAt`.** Every check writes it; an indexed column rules out HOT updates,
  so each check would rewrite every index entry, the trigram GIN included.

## Auth & security invariants

Behavior and trust model: [security.md](security.md). The invariants a change can break:

- **An HttpClient whose URL path carries a secret must call `.RemoveAllLoggers()`** — default logging
  writes the full URI and redacts only the query. Discord, Telegram, and outbound webhooks do this in
  `DependencyInjection`. **Register the interface as the typed client** (`AddHttpClient<IFoo, Foo>`): a
  separate `AddScoped<IFoo, Foo>` resolves the default `HttpClient`, which silently drops the timeout
  and `RemoveAllLoggers`. `DependencyInjectionTests` resolve each interface and assert no URL is logged.
- **A record that carries a credential masks it in `ToString()`.** Wolverine logs a failing message as
  "Invocation of {Message} failed!" and FluentValidation's exception repeats it, so a record's synthesized
  `ToString()` put attempted passwords in the logs. Mark the property `[property: Sensitive]` and override
  `PrintMembers` with `SensitivePrinter.PrintMembers(this, builder)` (`Ophi.Domain/Logging`). Do not set
  Wolverine's `FailureLogLevel` to `None` instead: that hides real handler failures. `SensitiveRecordTests`
  fails on an unmarked credential-named property (`Password|Token|Secret|WebhookUrl|TopicUrl|Key$`) or an
  unmasked one; generic names that hold a credential (an outbound webhook's `Url`) need the attribute by hand.
- **API keys cannot manage API keys.** Create and delete use `AuthPolicies.SessionOnly`; otherwise a
  leaked write key mints a non-expiring key that outlives its own expiry and revocation. Apply the
  policy to any new credential-management endpoint. (`ChangePassword` and `DeleteAccount` are safe for
  a key: both re-verify the current password.) An endpoint that re-issues the session cookie needs the policy
  too, or a key is exchanged for a session: `UpdateProfile` has it, and the anonymous `ConfirmEmailChange`
  skips the cookie for a key.
- **Scraped text is attacker-controlled.** The merchant page sets the product name; HTML-encode it in
  any HTML output (`EmailService.Html`). Discord, Telegram, Pushover, and ntfy (JSON body, not headers) send it as plain text.
- **SecurityStamp rules for new endpoints:** any credential/identity mutation re-issues the cookie via
  `SignInUserAsync(id, email, name, stamp)` in the same request; after rotating call
  `stampGuard.Refresh(id, newStamp)`; after deleting a user call `stampGuard.Evict(id)`. Response records
  carry the stamp with `[property: JsonIgnore]`.
- **`ApiKeyScopeMiddleware` is middleware, not per-endpoint authorization**, so it can't be forgotten
  on a new slice. It must run after `UseAuthentication()`. `UseHttpMetrics()` and `RequestLoggingMiddleware`
  come before everything that can answer a request, `ExceptionMiddleware` included, or a rejection is not
  counted and an exception is counted as a 200. Unlike CSRF and rate limiting it is
  NOT skipped in Testing.
- **Cookie `Secure` policy is gated on `IsProduction()`**, not `!IsDevelopment()`, which would break Testing. An
  `http://` `APP_URL` relaxes it (`AuthSetup.AllowsPlainHttp`).
- **`Login` verifies a decoy hash for an unknown email** so response time doesn't reveal accounts. The
  decoy comes from the injected `IPasswordHasher<User>` so it tracks tuned iteration counts. On
  `SuccessRehashNeeded` it stores the new hash with `User.UpgradePasswordHash`, never `ChangePassword`
  (that rotates the stamp and signs out every other session).
- **`ForgotPassword` does no lookup on the request path.** It publishes `SendResetEmail`, handled in
  the API process, so known and unknown emails cost the same. Keep new account-existence-dependent
  work in that handler.
- **Never put a raw token on a Wolverine message.** Durable envelopes live in Postgres (and in every
  dump). `UpdateProfile.SendEmailChangeConfirmation` carries only the user id and the pending address;
  its handler issues the token and sends nothing when the pending address has changed since.
- **Token links confirm on a click, never on page load.** Mail link scanners open links and some run
  scripts (`/auth/confirm-email`).
- **CSRF:** a 403 "Missing required request header" from curl means no `X-Requested-With`.
- **Rate limits** are effectively unlimited in Development (e2e registers many users from one IP).
  Testing skips the limiters, so `ForwardedHeadersTests` and `RateLimitPipelineTests` rebuild the
  registration on a bare TestServer. `UseRateLimiter` must run after `UseAuthentication`, or every
  partition is the client IP; `UseOphiAuthenticationAndRateLimiting` owns that order (and the per-IP
  guard in front) — change it there, not in `Program.cs`. A new endpoint that calls a caller-chosen URL
  takes `RateLimitPolicies.OutboundFetch`.
- **Trusting `X-Forwarded-For` is safe only while every path from a trusted address overwrites it.**
  If the SvelteKit hook ever passes client headers through, any client picks its own partition and the
  `auth` limit stops limiting. `handle.test.ts` and `ForwardedHeadersTests` guard both sides.

## API & backend patterns

- **Entity state that has a domain method is `init`-only.** `Alert`, `Product.Status`/`HasPriceAnomaly`
  and the `ProductUrl` scrape-health fields use a private `_camelCase` backing field (EF maps it by
  convention) with a public `init`, so construction and test arrange still use object initializers but
  later writes must go through the methods. A new mutation needs a method, not a setter.
  `has-pending-model-changes` stays clean. The prices stay settable because the static
  `ProductPriceAggregator` writes them.
- **A `List<string>` column uses `HasCommaSeparatedConversion()`** (`Persistence/StringListConversion.cs`).
  A bare `HasConversion` has no value comparer, so EF compared by reference and an in-place `Add` was
  silently not saved (#66).

- **Settings API:** nullable int fields use sentinel `0` = "clear to null" (a `When` guard + `Must()`).
  Check-interval cascade: `product.CheckIntervalMinutes ?? user.DefaultCheckIntervalMinutes ?? 60`,
  overridden while a failure backoff runs.
- **Metric cardinality:** price gauges carry only `product_id` + `store`; names live on
  `ophi_product_info{product_id, product_name}`, joined in Grafana with
  `* on(product_id) group_left(product_name) ophi_product_info`. Never add `product_name` to the gauges.
- **`ExceptionMiddleware` owns the 4xx for errors that are not ours** (bad request, bad form, NUL in text,
  concurrent change). A `Delete*` slice whose row is already gone succeeds: use `dbContext.DeleteAsync`.
- **OpenAPI schema ids of nested types include the slice name** (`AddProductRequest`), or all the
  `Request`/`Response` records share one schema.
- **Anchor validator regexes with `\z`:** `$` also matches before a trailing newline.
- **Enum → API strings:** `Enum.ToApiString()` lowercases the first letter only (`PercentDrop → "percentDrop"`).
- **`SaveChangesAsync` keeps a `CreatedAt` the caller set.** Restore uses it to keep a product's URL order
  (the first is the primary one).
- **CSV import:** CsvHelper with trim+lowercase header matching and silenced
  `HeaderValidated`/`MissingFieldFound`/`BadDataFound`, so optional columns are forgiving.
  An export must import again: several URLs of a product share the `url` cell (` | `), and a text cell that a
  spreadsheet would run as a formula gets a leading `'`, which the import removes.
- **Do not parse fetched HTML with AngleSharp's `OpenAsync(req => req.Content(html))`.** It decodes the string
  again by its `meta charset` ("CafÃ©"). `HtmlCharset` picks the encoding once and parses the string.
- **A client that fetches a user-chosen URL uses `.UsePublicAddressesOnly()`** (`PublicAddressHandler`):
  today the scraper, the webhook dispatcher, and ntfy. Fixed-host clients (Telegram, Pushover, ECB, Discord's
  prefix-validated URL) do not need it. `DependencyInjectionTests.UserUrlClient_UsesThePublicAddressHandler`
  lists the guarded clients — add a new one there. Do not put back a system proxy (`UseProxy`) or a
  dual-mode socket: the callback would check the proxy, not the target. The scraper's `UpstreamProxy`
  is safe because `PinnedConnector` checks the target first and tunnels to that IP — never pass the
  proxy a hostname (no absolute-form forwarding, no SOCKS ATYP 3). Its route depends only on the
  target host, so pooled connections and per-connection browser routing stay consistent.
  The webhook and ntfy clients use `.UseWebhookAddressPolicy()` instead: the same handler with
  `WebhookAddressPolicy.IsBlocked`, which re-opens only the operator's `Webhooks:AllowedNetworks`
  (limited to `AddressPolicy.ReopenableNetworks`). Never pass that policy to the scraper.
- **`BlockedDestination` never falls back to Playwright** (`HybridScrapingService`): the browser would be
  refused too, with a less precise error.
- **Chromium runs only through `PinnedSocksProxy`** (`PlaywrightBrowserManager`). Keep `Bypass = "<-loopback>"`
  and the `--force-webrtc-ip-handling-policy=disable_non_proxied_udp` flag; without either, connections
  skip the proxy. Do not add a `RouteAsync` address guard: it misses redirect hops, disables the HTTP
  cache, and its verdict differs from the proxy's. `PinnedSocksProxyBrowserTests` (Integration trait,
  not run in CI) proves both with a live listener at the blocked target.
- **Scraping config order:** the store config loads BEFORE `FetchPageAsync` so `CustomUserAgent` reaches
  the request. `NewPageAsync(userAgent: null)` picks a random `BrowserProfiles` profile.
- **Store clearances** (`StoreClearance`, `ChallengeSessionManager`): a saved clearance replaces the
  store config's `CustomUserAgent` in `PlaywrightScrapingService`, because the cookies are bound to the
  browser that earned them. `StoreClearanceStore` reads and deletes with `ExecuteDelete`/`AsNoTracking`:
  the worker calls it inside a scrape whose handler shares the scoped `OphiDbContext`, and a
  `SaveChanges` there would flush the handler's pending changes early. Sessions live in the API
  process (Chromium only with `INSTALL_CHROMIUM`). `GET /challenge` re-checks the blocked URLs with
  top-level `RetryScrapeProductUrl` invokes from the endpoint, not from inside the handler.
  `ChallengeSessionBrowserTests` (Integration trait) proves the loop in a real Chromium.
- **The Playwright driver is recycled** (`PlaywrightBrowserManager`): the node `run-driver` process
  grows for as long as it lives (about 100 MiB/day on the worker), so the manager disposes the
  `IPlaywright` (which ends the driver) and the browser after 200 contexts or 6 hours, at the next
  `NewPageAsync` with no context open. Open contexts are counted per driver generation through
  `IBrowserContext.Close`, so callers must close the **context**, not only the page, or every recycle
  waits (logged once per generation). `PlaywrightDriverRecycleTests` (Integration trait) proves the old
  driver process exits. Both also end after 5 idle minutes (about 250 MiB).
- **A hostile page must cost one failure, not a slot or the process.** `HtmlCharset.ParseAsync` stops the
  parser after 5 s (60 KB of unclosed tags became gigabytes), `FetchTimeout` covers a body sent byte by byte,
  and `HybridScrapingService.Deadline` (4 min, below the message timeout) records the rest as `NetworkError`.
  Text patterns run on whole pages: no two adjacent `\s*`, and no JSONPath `search()`/`match()`.
- **`BrowserCannotHelp` and `RateLimited` skip the Playwright fallback.** A 404 does not: some stores answer
  the plain client with one, and `NotFound` pauses the URL.
- **`PublicAddressHandler` keeps no cookies and follows no redirects.** `PageRedirectHandler` does both per
  page load; `PostToUserEndpointAsync` re-sends a moved webhook's POST (the framework makes it a GET and calls
  the page it lands on a success) and never reads the reply.
- **Empty 2xx:** `client.ts` special-cases body-less `202`/`204`; treating them as errors once showed a
  false "Failed to retry scrape" toast.
- **TimeProvider:** production code uses injected `TimeProvider` (static Wolverine handlers take it as a
  parameter). `OphiDbContext.SaveChangesAsync` and the `CreateApiKey` validator use `DateTime.UtcNow`
  by design.

## Build & analyzers

- **Every C# warning is an error** (`Directory.Build.props`). For a CAxxxx: fix the code; if it is an
  EF expression-tree false positive (culture-invariant string APIs don't translate, and `lower()` must
  match the trigram index), extend the documented downgrade in `.editorconfig` — never a `#pragma`.
- **Roslyn CS8602 false positive:** `config?.Member` in an expression with an `await` can poison flow
  analysis for a later non-null dereference. Remove the misleading `?.`; don't null-forgive the later line.

## Frontend (Svelte 5) gotchas

- **Never read back a `$state`/store in the same `$effect` that writes it** — proxies make
  `current !== newValue` re-fire forever (`effect_update_depth_exceeded`), often only on a rare path.
  For one-shot loader logic use `onMount` + the raw `data` prop.
- **After Back, filters mirrored with `replaceState` are in `page.shallow?.url`**, while `page.url` is the
  address from before it. A page that is navigated to from itself is reused, so read the URL in
  `afterNavigate`, not only at init (dashboard).
- **A page renders its list from `data`, not from a `#lib/stores/*` module.** Copying `data` into a
  store inside `$effect` means the server HTML (effects do not run there) shows the empty state until
  hydration. Use a writable `$derived(data.x)` for local edits; a new load replaces it. Never call a
  store's `set` outside an effect either: a module-level `$state` is shared by every request on the
  server, so one user's rows would render into another user's page. `list-pages.ssr.test.ts` renders
  pages with `svelte/server` (a `// @vitest-environment node` file) to catch the empty flash.
- **`/products/[id]` is one component for every product.** A handler takes `productId` before its first
  `await` and writes `product` only if it is still that id (`reload(id)`), or a slow answer shows the
  product the user has left.
- **`$derived.by()`** for function-based derived values; no colons or slashes in `class:` directives.
- **`liveRefresh()`** (`#lib/utils/liveRefresh.ts`) is THE pattern for SSE + poll-fallback surfaces.
  Make its `refresh` once per component with `coalesce()` (not inside the effect, which re-runs).
  A tab hidden for 5 s also closes its stream (6 connections per server over HTTP/1.1), so a surface
  must refresh on reconnect, as `liveRefresh` does.
  The SSE URL is `${API_BASE}/events` — `API_BASE` already contains `/api/v1` (`liveUpdates.test.ts`
  guards the doubled prefix). `liveUpdates` closes the `EventSource` on every error and reconnects
  on its own backoff (2 s doubling to 60 s, jittered, none while the tab is hidden), then refreshes once for the missed pushes; the browser's
  built-in retry hit a down server every few seconds from every tab (#86).
- **The service worker's account caches** (`ophi-pages`, `ophi-api`; rules in
  `#lib/offline/cache-policy.ts`) hold one account's data. They survive app updates, so they must be
  cleared at every session boundary (`endsSession`) and on a 401. A new API read the offline pages need
  goes in `OFFLINE_API`; anything else is never saved.
- **CommandPalette must keep its `if (!isOpen) return` keydown guard**, or Enter/arrows are hijacked app-wide.
- **No unguarded secure-context-only APIs** (`crypto.randomUUID`, `crypto.subtle`, `navigator.clipboard`).
  Self-hosted instances are often opened over plain HTTP on a LAN address, where these are `undefined`;
  `localhost`, jsdom, and Playwright against `localhost` all hide it. A toast id from `randomUUID` once
  turned a successful registration into a "crypto.randomUUID is not a function" error. Use a counter for
  local ids; wrap clipboard writes in `try` with a manual-copy fallback (`ApiKeyCreateModal`).
- Shared building blocks: `shared/Modal.svelte`; `shared/SectionCard.svelte` (pass the lucide icon via
  its `icon` prop, and reuse the icon the app already uses for that concept); `menuKeyNav` for dropdown
  a11y; one `QuickAlert` per row in a `Map<productId, QuickAlert>`; `loadChart()` keeps Chart.js in its
  own chunk; `formatPrice()` in `#lib/format.ts` is pinned to en-US (tests assert `"$99.99"`), and so
  are `formatDate()` ("Oct 17, 2026") and `formatDateTime()` ("Oct 17, 2026, 4:28 PM"); no component calls
  `toLocaleDateString()`. A status shows through `formatStatus()`, not CSS `capitalize`, so screen readers
  read the visible label.
- **One page frame.** The `<main>` in `routes/+layout.svelte` is the only page container (max width and
  padding); a page adds no `max-w-*`/`mx-auto` of its own, or its edge drifts from every other page.
  Every authenticated page starts with `shared/PageHeader.svelte` (title, optional description,
  `actions` snippet). Counts go in `shared/InlineStats.svelte`; `StatCard` is only for numbers that
  are the page's content (product price stats, scrape health). A page whose filter chips already show
  the counts (stores) has no stat row.
- **The dashboard table needs the full frame width.** The Recent activity rail sits beside the gallery
  only; in table view it drops below. The table is an `@container` and hides its 30-day and 90-day
  columns under 68rem of its own width, so the row menu never scrolls out of view.
- **Colours come from the semantic tokens in `app.css`** (`price-drop/increase/unchanged` and their
  `-subtle` backgrounds, `success`, `warning`, `danger`, `surface-*`, `brand*`; inputs, selects and
  secondary buttons take `bg-surface-field` and `hover:bg-surface-field-hover`). Each token carries its
  own `.dark` value, so a component adds no `dark:` pair for it; a price change maps through
  `#lib/utils/priceColors.ts`. Chart series take `chartSeriesColor(i)` from `#lib/utils/chart.ts`, which
  has no green or red (they mean "dropped" and "rose"). No component uses raw `red-*`/`green-*`/`amber-*`
  for a status any more; the only raw status-hued class left is the yellow favourite star.
  `danger`/`success` are text colours (red-400/green-400 in dark mode), so they take tints
  (`bg-danger/10`) but not solid fills under white text: that fails contrast in dark mode. A solid
  red fill under white text (delete buttons, the unread badge) takes `bg-danger-solid` and
  `hover:bg-danger-solid-hover`, which keep red-600/red-700 in both modes.
  `warning` means "needs attention" (a dormant alert); a normal active state (a toggle that is on, an
  active status) takes `brand`, not green or yellow. A category label that is not a state (a "Custom"
  store, a landing feature icon) takes a neutral gray or a brand colour, never a status colour.
- **The neutral scale, radii and shadows are overridden once in the `@theme` block of `app.css`**, so
  every `gray-*`, `rounded-*` and `shadow-*` utility takes them. The dark end of the gray scale is the
  dark theme's surfaces (900 page, 800 card, 700 field or divider), so `dark:bg-gray-800` equals
  `bg-surface-1`; change a gray and its `surface-*` twin together, and the canvas copies in
  `getChartThemeColors()` with them. A card at rest is `bg-surface-1` with a
  `border-gray-200 dark:border-gray-700` border and no shadow, ring or hover lift (a card that is itself a link may take `hover:shadow-md`);
  `shadow-md` and up are for things that float (menus, modals, toasts, the command palette). The
  landing page follows the same recipe; its hero preview is static markup that reuses
  `PriceChangeChip` and the price tokens, so it changes with the app.
- **A full-page Playwright screenshot can show a chart with axes and no line.** A viewport or element
  screenshot of the same page shows the line, also after a real viewport resize. Check a chart with
  one of those.
- **Native form controls are themed once in `app.css`.** `accent-color` and `color-scheme` are set on
  `:root`/`.dark`, so a checkbox or radio adds no `accent-*` class. Number fields have no spinners. A
  `<select>` takes the `form-select` utility (chevron and right padding) and sets `pl-*`, never `px-*`,
  which would put the text under the chevron.
- **Tap targets are 44 × 44 px at every width.** Buttons, links styled as buttons, selects and inputs
  take `min-h-11` (an `<a>` also needs `inline-flex items-center`); icon-only buttons add `min-w-11`
  and negative margins (`-my-2`) where the row must not grow; a checkbox sits in a 44 px `<label>`. A
  control that must look smaller (switch track, pill link, breadcrumb) takes the `tap-area` utility. A
  destructive button next to frequent ones opens `ConfirmModal`.

## Testing recipes

- **Never wait for `networkidle` in e2e** — the app-wide SSE connection keeps the network busy on every
  signed-in page. Wait for `body[data-hydrated]` (set in the root layout's `onMount`;
  `BasePage.waitForPageLoad()` uses it) and for concrete responses (`page.waitForResponse`). The marker
  also stops pre-hydration clicks hitting native form behavior.
- **e2e locators use `data-testid` or roles, never styling classes.** A `.bg-surface-2.rounded-lg`
  alert-row locator matched nothing after a restyle, and only the nightly run caught it. A form error is
  `[data-form-error="box"]` (set by `FormError`); a `ConfirmModal` is its `aria-labelledby="confirm-modal-title"`
  dialog. A role name matches substrings unless `exact: true` (`Dashboard` also matched `Ophi dashboard`).
- **Settings-area e2e recipe** (`/settings/*`, `/scrape-health`):
  1. Clicks that open modals/toggles go inside `expect(...).toPass()`.
  2. Fills on fields re-synced by an on-mount `$effect` use `fillStable`
     (`e2e/pages/account-settings.page.ts`): fill → `waitForTimeout(300)` → assert the value held, all
     inside `toPass`. A plain `toHaveValue` retry can pass before hydration clobbers it.
  3. Seed and clean up via `TestApi`; assert durable state (reload, API GET), never toasts.
  4. Non-destructive specs share TEST_USER with settings snapshot-restore in `afterEach` and run serial;
     destructive account tests register throwaway users.
- **Wolverine-handler smoke** (non-mutating): a bad-credentials login → **401** proves codegen and
  scoped-DbContext service location work in the container; 500 = codegen; 403 = missing `X-Requested-With`.
- **In-worker scrape probe** — the only trustworthy view of what the scraper sees, since a desktop
  browser has a different network and fingerprint. Pipe a script that requires `/app/.playwright/package`
  into the worker's bundled node: `docker exec -i -e PLAYWRIGHT_BROWSERS_PATH=/app/.playwright-browsers
  <worker-container> /app/.playwright/node/linux-<x64|arm64>/node -`. A suspiciously small price is
  usually a page without a buy box (only accessory/financing prices).
- **Internal types in theories:** `TheoryData<T>` with an internal `T` trips CS0050/CS0051 — use
  `IEnumerable<object[]>` and cast.
- **FluentValidation:** `TestValidate()` + `ShouldHaveValidationErrorFor`; `RuleForEach` inference needs
  the `Expression.Convert(body, typeof(IEnumerable<T>))` workaround.
- **Replacing the DbContext in `OphiWebApplicationFactory`** must also remove
  `IDbContextOptionsConfiguration<OphiDbContext>`, or the postgres options lambda still runs. It
  uses a temp-file SQLite DB with a connection per context. Do not go back to one shared
  `:memory:` `SqliteConnection`: it is not thread-safe, and a background handler that opens a context
  while a test queries gets `SQLITE_BUSY` and its message goes to the error queue.
- **The runner is Microsoft.Testing.Platform** (xunit.v3 4 dropped the VSTest bridge, and the .NET SDK
  rejects VSTest from 10 on). Three pieces must stay in sync: `global.json` `"test": {"runner": ...}` (keep it
  free of an `sdk` section), `UseMicrosoftTestingPlatformRunner` in `Directory.Build.props`, and
  `<OutputType>Exe</OutputType>` in each test csproj. Flag spellings are documented in the `ci.yml`
  Test step; check `--help` on the built test exe, not online guides.
- **A filter that matches nothing is the failure mode to watch.** Prove a new filter with
  `--list-tests` (`Discovered N tests.`) against `main`, not a number written in a doc. MTP exits 8
  when an assembly runs zero tests; don't silence it with `--ignore-exit-code 8`.

## CI gates and the bug classes behind them

Each gate exists because its class once merged green. Each job runs only when a PR touches paths it can
catch (the `changes` job in `ci.yml`); a weekly run executes everything. Narrowing a job's paths removes
its gate for those paths.

| Gate (ci.yml) | Bug class it guards |
|---|---|
| Frontend `bun run check` | Valid-JS type errors: a non-existent API-client method compiles and 500s at runtime (`getApiKeys` vs `listApiKeys`). Also run locally by the svelte-check Stop hook. |
| Frontend `bun run build` (`VITE_API_URL=/api/v1`) | Build-only failures: an illegal non-`_` named export from `+page.ts` passes svelte-check and vitest but 500s the route and fails the adapter `analyse` step. `client.ts` throws at import if `VITE_API_URL` is unset. |
| Frontend `bun run lint --max-warnings 0` | ESLint regressions, warnings included. Exceptions take a targeted `eslint-disable` with a reason, not a relaxed gate. |
| `docker` matrix (Dockerfile, root build-config or `.csproj` changes) | Container-only breaks: root build-config files (`Directory.*.props`, `.editorconfig`, `global.json`, `nuget.config`) must be `COPY`d before `dotnet restore` in every `docker/Dockerfile.*`, and `.editorconfig` globs must be prefix-independent (`**/…`) because the container flattens `src/`. |
| Backend tests (`--filter-not-trait "Category=Integration"`, Postgres service) | Provider-sensitive behavior (above), and **Windows-dev vs Linux-prod divergence**: `Uri.TryCreate("/blocked", UriKind.Absolute, …)` is false on Windows but true on Linux (`file:///blocked`). A backend test that fails only in CI is this class before it is a flake. |
| Backend vulnerable-package scan | Known-CVE NuGet packages, transitive included. |
| Frontend `bun audit --audit-level=high` | High/critical npm advisories. The lockfile had reached 31 high, some in code adapter-node bundles into `build/` (`devalue`), because nothing failed on them. Lows and moderates do not gate. |
| Nightly e2e (`e2e.yml`; skips when `main` has no commits in 25 h) | Runtime-only route breakage the unit and build gates can't see. |

Coverage targets are advisory, not CI-enforced.

## Deployment gotchas (why the Docker config looks the way it does)

- **The web image runs adapter-node on Node, not bun** — bun's `node:http` resets proxied POST bodies.
  The `/api/*` proxy in `#lib/server/handle.ts` strips `Content-Encoding`/`Content-Length`/
  `Transfer-Encoding` and hop-by-hop headers, or the browser gunzips an already-decompressed body.
  It streams request bodies and must not let the body be cancelled: adapter-node's cancel destroys
  the client socket, and the API's early answer (413, 401) is lost with it.
- **Data Protection keys persist to the `ophi-data` volume** (`AuthSetup.cs`, skipped in Testing);
  without it every `api` recreate logs everyone out. The data dir must be writable by the non-root user.
- **Runtime stages must not hardcode an arch.** The worker's Playwright node path follows `TARGETARCH`
  (`linux-x64` does not exist in an arm64 publish). CI builds amd64 only, so nothing guards this.
- **Image size rules for the Playwright layers** (the worker was ~4 GB without them):
  - Never `chown -R` in a later layer than the files it touches — the layer stores a second full copy.
    Use `COPY --chown` and chown inside the installing `RUN`.
  - The publish passes `-p:PlaywrightPlatform=linux-<arch>`. `-a` does not reach the
    `Ophi.Infrastructure` project reference, which otherwise adds the build host's node (~120 MB) to a
    cross-built image.
  - `install --only-shell`: `Headless = true` without a channel runs `chromium-headless-shell`. Setting
    a `Channel` or `Headless = false` in `PlaywrightBrowserManager` needs the full Chromium back.
  - The driver is moved out of the publish output and copied before the app files, so a code change
    reuses the browser layer. The api image has no driver unless `INSTALL_CHROMIUM=true`.
- Rebuild one service without cycling its dependencies: `docker compose up -d --build --no-deps <svc>`.
- `NODE_OPTIONS=--dns-result-order=ipv4first` is scoped to the browser-install RUN line because IPv6 to
  the Playwright CDN hangs on some networks.
