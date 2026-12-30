# Security

## Authentication

- **UI:** cookie sessions (ASP.NET Core Identity, PBKDF2). In Production the cookie is
  always `Secure`, unless `APP_URL` names a plain `http://` address other than localhost. That is the
  operator's opt-in for a home network without a certificate, and it logs a warning at start.
- **Scripting:** bearer API keys (`ophi_...`), SHA-256 hashed at rest, with optional expiry and scopes.
  `ApiKeyScopeMiddleware` refuses a key without `write` on any method other than
  GET/HEAD/OPTIONS/TRACE. The rule is method-based, so read-only keys are also refused on non-mutating
  POSTs (`/stores/detect`, `/stores/test`, `/webhooks/{id}/test`). That cost is accepted. Keys are
  created and deleted from a signed-in session only (403 for a key), so a leaked key cannot mint a
  replacement that outlives its expiry or revocation. A key also sees only the scheme and host of a
  webhook URL, because the path is often a credential.
- **Security stamp:** each session cookie carries the user's stamp, which `SecurityStampGuard` checks
  on every request (60 s cache). A password change or reset rotates the stamp and signs out every
  other session; the caller gets a fresh cookie.

  An open event stream asks the guard again every round, so it ends too. **Sign out everywhere**
  (Settings, Account) rotates the stamp without a password change.

  > The stamp protects cookie sessions only. API keys survive a password change or reset. After a
  > suspected compromise, sign out everywhere with "Also revoke all API keys".

- **Account changes** (`/account/*`): changing the email or deleting the account needs the current
  password, so a hijacked session cannot take over or destroy the account. Deletion is a hard delete
  over everything the user owns. These endpoints use the `auth` rate-limit policy.
- **Email change verification:** with SMTP configured, a new email only becomes the login after the
  link mailed to it (valid 24 h) is confirmed; the old address gets a notice. Confirming also voids
  any password-reset link sent to the old address. Without SMTP no link can be sent, so the
  password-gated change applies at once. The pending address is not shown again after a reload.
- **Address of a new account:** registered while the server has SMTP, an account gets no alert or test
  mail until the link mailed to it is confirmed, so nobody can sign up a stranger's address for mail.
  Sign-in and the other channels work at once. Accounts from before this rule count as confirmed.
- **CSRF:** `CsrfMiddleware` refuses any non-safe request without an `X-Requested-With` header.

## Closing sign-up

`Registration:Enabled=false` (compose: `REGISTRATION_ENABLED=false`) makes `POST /auth/register`
return 403 `RegistrationDisabled`. The check runs before the duplicate-email lookup, so it reveals
nothing about existing accounts. Sign-up stays open while the instance has **no** accounts, so a fresh
deployment can create its owner — create yours before you expose the URL. `GET /auth/registration`
reports the state so the UI can hide the form. The default is open.

## Webhooks to your own network

Outbound webhooks refuse private and reserved addresses, like the scraper, so by default they cannot
reach a Gotify, ntfy, Apprise or Home Assistant on the LAN or a tailnet. `Webhooks:AllowedNetworks`
(compose: `WEBHOOK_ALLOWED_NETWORKS`, comma-separated CIDRs such as `192.168.1.0/24,100.64.0.0/10`)
re-opens those networks for webhooks only. The scraper still refuses them.

- Only networks inside 10.0.0.0/8, 172.16.0.0/12, 192.168.0.0/16, 100.64.0.0/10 and fc00::/7 are
  accepted. Any other entry, or one with host bits set, stops the API and the worker at startup.
  Loopback, link-local (cloud metadata) and the other reserved ranges stay closed.
- The check still runs on the resolved address of every connection and redirect hop.
- With any network listed, webhook URLs may also use `.local` / `.internal` names.
- **Never list the network the Ophi containers run on.** Compose bridge networks sit inside
  172.16.0.0/12 (or 192.168.0.0/16). With that range listed, a webhook to `http://db:5432/` or
  `http://api:5000/` resolves into it and is sent, so any account can probe the stack's own
  containers. List the LAN `/24` or the tailnet range, never a whole private block.
- **Every account on the instance can send webhooks to the listed networks.** Use it on a
  single-operator instance, or with sign-up closed, and list the narrowest networks that work.

## Rate limits and the client IP

A per-IP guard (600/min) runs before authentication, so a flood of made-up API keys cannot reach the
key lookup unthrottled. The other limiters run after authentication: the global limiter (120/min)
partitions by user, or by client IP when anonymous; the `auth` policy (10/min) partitions by client
IP. Creation endpoints (products, alerts, stores, webhooks) have per-user sliding windows. Endpoints
that call a caller-chosen URL (store detect/test, webhook and notification-channel tests) share the
per-user `outbound-fetch` policy (10/min), and the webhook test returns one generic error so its
failures cannot map internal hosts. In the global limiter an API key has its own partition, so a leaked key
cannot use up its owner's quota and block its own revocation. Development lifts all limits.

Request bodies are limited to 1 MB, 16 KB on the credential endpoints (`RequireAuthLimits`), and more only
on the two imports. A refused command is logged with its fields, so without the limit one anonymous login
with a huge "email" filled the log.

The API sees the client IP only through a proxy:

- The API honours `X-Forwarded-For` (last hop only) from loopback plus the CIDRs in
  `ForwardedHeaders__KnownIPNetworks` (compose: `FORWARDED_HEADERS_KNOWN_NETWORKS`). Any caller that
  reaches the API from a trusted address can claim any client IP.
- Connections to a published Docker port arrive from the bridge gateway. Trusting the bridge range
  therefore trusts every caller of that port. The compose stack publishes `:5000` on
  `127.0.0.1` (`API_BIND`) and leaves the setting empty, so all clients share one per-IP bucket. Set the bridge range
  (e.g. `172.16.0.0/12`) only while the API port is unreachable by untrusted clients.
- The SvelteKit hook (`#lib/server/handle.ts`) overwrites `X-Forwarded-For` with the socket address
  and drops client-supplied `Forwarded` / `X-Forwarded-*` / `X-Real-IP`. Behind another reverse proxy
  in front of `web`, set adapter-node's `ADDRESS_HEADER` so the hook forwards the real client.

## SSRF

Every URL-accepting slice runs `.MustBeValidHttpUrl()` (`ProductValidationRules.IsPrivateOrReservedHost`).
It allows only HTTP(S) and blocks `localhost`, `*.local`, `*.internal`, loopback, RFC 1918,
link-local (incl. `169.254.169.254`), CGNAT, `0.0.0.0/8`, and the private IPv6 ranges. IPv6
literals with an embedded IPv4 address (mapped or IPv4-compatible) are unwrapped first.

That check is on the literal host only, for a fast 400. The real control is at connect time: the
scraper's and the webhook dispatcher's HTTP clients use `PublicAddressHandler`. It resolves the host,
drops every address `AddressPolicy` blocks (the ranges above, plus multicast, `240.0.0.0/4` and NAT64
`64:ff9b::/96`), and connects to an address it checked, so DNS rebinding cannot swap the address. It
follows no redirect itself: its callers do, and every hop goes through the same check. A refused scrape is
`BlockedDestination`; its message never contains the resolved address. The client ignores
`HTTP(S)_PROXY`, because with a proxy the check would see the proxy, not the target.

**Browser path (`RequiresJavaScript` stores).** Chromium launches through `PinnedSocksProxy`, an
in-process SOCKS5 proxy on 127.0.0.1. Chromium sends the hostname, and the proxy resolves it and
connects with the same check-then-connect code as the HTTP path (`PinnedConnector`). So every browser
connection is checked: navigation, each redirect hop, sub-resources and WebSockets. TLS runs
end-to-end through the tunnel. The bypass list is `<-loopback>`, because Chromium otherwise sends
loopback directly. WebRTC UDP does not use a SOCKS proxy, so the browser launches with
`--force-webrtc-ip-handling-policy=disable_non_proxied_udp`. Chromium reports a refused connection
as `ERR_SOCKS_CONNECTION_FAILED`, the same code as a down host. A pre-check on the start URL therefore
returns `BlockedDestination` before a page opens; a blocked redirect hop is still refused, but shows
as a generic failure. A blocked HTTP scrape never falls back to Playwright.

**Upstream proxy (`SCRAPE_PROXY_URL`, `SCRAPE_PROXY_DOMAINS`).** Scrapes of the listed domains, on
both paths, leave through the operator's proxy. The check above still runs first: Ophi resolves the
host, drops blocked addresses, and asks the proxy to tunnel (HTTP `CONNECT` or SOCKS5) to the checked
IP address. The proxy never receives the hostname, so it cannot resolve it to an internal address.
Consequences:

- DNS is resolved by Ophi, not at the proxy. CDNs usually choose by the connecting address (the
  proxy), so this rarely matters.
- `http://` targets also use `CONNECT`. A proxy that allows `CONNECT` only to port 443 fails them.
- The proxy itself is trusted: its own address is not checked, so it may run on the host or a LAN.
- The URL and credentials are never logged or put in an error message. Webhooks and ntfy never use
  the proxy.

**Challenge sessions (`CHALLENGE_SOLVING`, off by default).** The API runs a Chromium page for a
user and forwards the user's mouse and keyboard input to it.

- The browser is the same `PlaywrightBrowserManager` as scrapes, so every connection goes through
  `PinnedSocksProxy` (and the upstream proxy for listed domains). The page has no address bar, but a
  link click can still navigate anywhere a scrape can.
- Input is limited to pointer presses inside the viewport, typed text (256 characters at most), and
  a key allowlist without modifiers.
- A session starts only for the user's own URL whose last check was blocked. There is one session
  per user and three in total. A session closes after 2 minutes without a request, and after 10
  minutes in any case. Starting a session uses the outbound-fetch rate limit. The frame poll and
  the input endpoint skip the global per-user limit, because the poll alone (twice a second) reaches it.
- The saved storage state can hold the user's login at the store, because the user can type into
  the page. It is per user, never returned by the API, never in a backup, and deleted with the
  account.
- The flag also sets the `INSTALL_CHROMIUM` build arg, so a deployment without it has no browser in
  the API image.

## Other measures

- FluentValidation runs as Wolverine middleware for each command that has a `Validator`; EF Core
  parameterizes queries.
- The API sets a strict Content-Security-Policy, `X-Frame-Options: DENY`, `nosniff` and
  `Referrer-Policy`. SvelteKit pages get the same headers from the hook, and a CSP from `csp` in
  `src/Ophi.Web/vite.config.ts`: scripts from the app only (nonce), inline styles allowed, images from
  any HTTP(S) host (store images, sent without a referrer). `connect-src 'self'`, so `VITE_API_URL`
  must be a path on the web app's origin.
- `/metrics` requires the `MetricsToken` bearer token. In Production without a token the endpoint
  is not mapped, because its gauges expose every user's tracked products and prices. Outside
  Production an unset token leaves it open, with a startup warning.
- Secrets come from environment variables only.
