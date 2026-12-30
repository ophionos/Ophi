# Features — non-obvious behavior

The README lists what Ophi does. This file holds only the behavior a user or operator would get wrong.

## Scraping

- **Tuned adapters:** Amazon and eBay (`StoreConfigs/`). Every other domain uses the generic
  `CommonSelectors` set (Open Graph, Schema.org, common price classes). A user's store config
  overrides the built-in one for the same domain.
- **A store can refuse your network.** Scrapes leave from the host that runs the worker, and some
  retailers block by origin. Test a failing store from that host, not from a desktop browser. A
  challenge page is reported as "Blocked by anti-bot protection", and a URL that keeps hitting one is
  paused. Resume it when your network changes. Or send that store through an upstream proxy:
  `SCRAPE_PROXY_URL` plus the store's domains in `SCRAPE_PROXY_DOMAINS` (operator setting; users
  cannot pick it). The browser path routes per connection host, so list a store's asset and API
  domains too if the store checks that they come from the same address.
- **Solving a challenge by hand (opt-in).** With `CHALLENGE_SOLVING=true`, a blocked URL gets a
  "Solve challenge" button. It opens the store page in a browser on the server and streams it to
  the user, who clicks and types on it. When the page is past the challenge, Ophi saves its cookies
  and User-Agent for that user and host (at most 7 days), and later browser scrapes start from them.
  It then re-checks the user's blocked URLs on that host. A clearance the store stops accepting is
  deleted, and the button comes back. This works for an interactive challenge, not for a store that
  refuses the network itself.
- **Adding an adapter without network access:** save the product page as
  `tests/Ophi.Infrastructure.Tests/Scraping/Fixtures/{store}-product.html` and add a case to
  `StoreConfigFixtureTests`. A fixture proves the config matches that snapshot, not that the store
  still serves the same page.
- **Display currency** (`/settings/account`): prices also show converted at ECB reference rates, with
  the native price first. Rates older than 4 days are labelled with their date. Conversion is display
  only — alerts, comparisons and the best-price rollup never use it.

- **Shipping rates** (`/api/v1/shipping-rates`, one per site host, per user): a flat cost with an optional
  free-above threshold, in its own currency. `User.ShowLandedPrices` is the display setting. Both travel
  in the account backup. The comparison (detail and cards) and product endpoints always return the
  landed price (price + shipping) next to the scraped one, with its own best product; the setting only
  chooses what the UI shows first. Rates are edited on the Stores page or from a product's URL row
  ("Set shipping"); the switch is in Settings → Account. With it on, comparisons rank, mark and order
  by the landed price, always labelled "incl. shipping"; charts, alerts and the dashboard stay on the
  scraped price.

## Baskets

- A basket holds products you buy together, with quantities (`/baskets`; add from a product page or the
  watchlist's bulk bar). A "store" is a site host, the same key as shipping rates.
- A store's total is the cheapest live price per item times quantity, plus shipping once per site on
  the subtotal. A store missing an item shows "n of m items" and is never the best store.
- No conversion: a site with prices in mixed currencies, or shipping in another currency, has no total.
  The display-currency figure under a total is approximate and never changes the order.
- The cheapest split buys each item at its cheapest site and adds shipping once per site used. The page
  says how much cheaper or more expensive it is than the best store; no search over store combinations.
- "Total over time" draws one line per store that is complete now, from the first moment it had every
  item. Shipping uses the current rate for every day, and out-of-stock periods do not show.
- A basket alert fires when the total at the best store, or at one chosen store, is at or under a
  target. The target takes the currency of that total. The check runs when an item's price changes; a
  quantity or shipping-rate change waits for the next price change. If a store's prices were wrongly read as
  dollars and the scraper corrects them, the target follows, as for product alerts. Notifications link to the basket,
  and webhooks get the `basket_alert_fired` event. Basket alerts have their own
  `Alerts:MaxAlertsPerUser` limit, apart from product alerts.

## Alerts and notifications

- Each channel (email, Discord, Telegram, Pushover, ntfy) has its own per-account switch. Turning one off
  silences only that channel; the in-app notification and webhooks still fire. Password-reset mail
  and the SMTP test send ignore the email switch. A new account gets alert mail once its address is confirmed.
- A channel that still fails after about four hours of retries, or a webhook that rejects the call, leaves
  one in-app notice until you mark it as read.
- When the worker stops, every page says since when no price was checked.
- Discord uses each user's own webhook URL. Telegram and Pushover use one operator bot/app; each user
  saves only a chat id or user key. Their settings cards are hidden when the server has no token.
  Both send plain text, so a product name cannot inject formatting.
- ntfy needs no server setup: each user saves a full topic URL (`https://ntfy.sh/<topic>` or a
  self-hosted server). The URL is never returned by the API or put in a backup, because anyone who
  knows a public topic can read it. A self-hosted server on a private network is reachable only
  inside the operator's `Webhooks:AllowedNetworks`.
- An alert can be set to fire **only when in stock**: it then follows the lowest price of the stores that
  have the product, and waits while none does. The headline price keeps a sold-out store's last price.
- `Alerts:MaxAlertsPerUser` (default 100) counts **active** alerts. Resuming a paused alert counts
  against it. Pausing keeps the trigger history. Both imports (CSV `target_price`, backup) create
  alerts beyond the cap as paused and say so.

## Account backup

`/settings/data` exports one JSON file with settings, tags, groups, stores, products, full price history,
alerts, shipping rates and baskets with their alerts. A file too large to upload again is served gzipped
(`*.json.gz`); restore takes either, up to 25 MB uploaded and 200 MB unpacked. Credentials and outbound webhooks are never included. Restore only merges: it never
overwrites, it skips a product with an already-tracked URL (or, for a product without a URL, one of the same
name without a URL; a basket still points at the tracked product), skips with a warning any item the API would refuse, merges
baskets by name (an existing basket keeps its quantities), and it restores settings only into an
account with no products. The compose `web` service sets `BODY_SIZE_LIMIT=26M` so uploads above
adapter-node's 512K default reach the API.

Both imports show a preview first (`?preview=true`: the same code runs, nothing is saved).

The CSV on the same page moves products only, of every status. `;`-separated and Windows-1252 files (European
Excel) are read; an unclosed quote rejects the file. Columns: `url` (several stores of one product separated by
` | `), `name`, `target_price` (`.` for decimals, no thousands separators), `currency` (3 letters; when
missing, the target takes the currency of the first price found), `tags`. A row that cannot be read is listed with its line number; the others import.

The operator backs up the whole database with `scripts/db-backup.sh` and `scripts/db-restore.sh`
(README § Database backup and restore).

## Offline

The app is a PWA. Offline it is read-only: the dashboard, product pages you opened, and their price
history come from saved copies, and a banner shows "Prices from <time>". A change fails at once with
"You are offline". Saved copies older than 7 days are not used. Login, logout, registration, account
deletion and any 401 delete them, so a shared device never shows the previous account's data.
Service workers need a secure context (HTTPS or `localhost`); over plain HTTP on a LAN address the
offline view does not exist.
