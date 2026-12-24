using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Ophi.Api.Common.Exceptions;
using Ophi.Api.Common.Extensions;
using Ophi.Api.Common.Helpers;
using Ophi.Api.Features.Baskets;
using Ophi.Api.Features.Settings;
using Ophi.Api.Features.Shipping;
using Ophi.Domain.Entities;
using Ophi.Domain.Enums;
using Ophi.Domain.Services;
using Ophi.Infrastructure.Formatting;
using Ophi.Infrastructure.Persistence;
using Ophi.Infrastructure.Persistence.Configurations;
using Ophi.Infrastructure.Settings;
using Wolverine;
using static Ophi.Api.Common.Validators.ProductValidationRules;

namespace Ophi.Api.Features.Account;

/// <summary>
/// Restores an <see cref="ExportBackup"/> file into the caller's account (B-1b).
/// <para>
/// <b>Merge only</b> — never deletes or overwrites: tags and comparison groups are matched by name
/// and reused, an existing store config with the same <c>storeId</c> is kept as it is, and a product
/// with any already-tracked URL is skipped whole, and settings are restored only into an account
/// with no products yet. Shipping rates are the exception: they are upserted on host. Baskets are matched by name
/// like comparison groups: an existing basket gains the file's products it lacks and keeps its own quantities.
/// Everything created gets a new ID. Active alerts
/// still count against <see cref="AlertSettings.MaxAlertsPerUser"/>; any beyond it arrive paused.
/// One transaction: a failure leaves the account untouched.
/// </para>
/// </summary>
public static class ImportBackup
{
    public const long MaxFileBytes = 25 * 1024 * 1024;

    public record Command(BackupBundle Bundle)
    {
        public Guid UserId { get; init; }
    }

    public record Response(
        bool SettingsRestored,
        int TagsAdded,
        int ComparisonGroupsAdded,
        int StoresAdded,
        int StoresKept,
        int ProductsAdded,
        int ProductsSkipped,
        int PricePointsAdded,
        int AlertsAdded,
        int AlertsPaused,
        int ShippingRatesRestored,
        int BasketsRestored,
        int BasketAlertsAdded,
        IReadOnlyList<string> Warnings);

    public class Handler(OphiDbContext dbContext, IOptions<AlertSettings> alertSettings, ILogger<Handler> logger)
    {
        public async Task<Response> Handle(Command command, CancellationToken cancellationToken)
        {
            var bundle = command.Bundle;
            if (bundle.Format != BackupBundle.FormatName || bundle.Version != BackupBundle.CurrentVersion)
            {
                throw new ApiException(
                    $"Not an Ophi backup this server can read (format '{bundle.Format}', version {bundle.Version}).",
                    400, "UnsupportedBackup");
            }

            // Deserialization leaves missing sections null; refuse rather than half-import.
            if (bundle.Settings is null || bundle.Tags is null || bundle.ComparisonGroups is null
                || bundle.Stores is null || bundle.Products is null
                || bundle.Products.Any(p => p?.Urls is null || p.PriceHistory is null || p.Alerts is null
                                            || p.TagRefs is null || p.CustomFields is null))
            {
                throw new ApiException("The backup file is incomplete or damaged.", 400, "MalformedBackup");
            }

            var userId = command.UserId;
            var user = await dbContext.Users.FirstOrDefaultAsync(u => u.Id == userId, cancellationToken)
                ?? throw new NotFoundException("User not found");

            var warnings = new List<string>();
            await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);

            // Settings are only restored into an account with no products yet — the migrate-to-a-new-
            // account case. Anywhere else they are the user's current choices, and merge-only means
            // the file never overwrites them.
            var settingsRestored = false;
            if (await dbContext.Products.AnyAsync(p => p.UserId == userId, cancellationToken))
                warnings.Add("Settings were left unchanged: they are only restored into an account with no products yet.");
            else
                settingsRestored = ApplySettings(user, bundle.Settings, warnings);

            // --- Tags and comparison groups: reuse by name (case-insensitive), else create ---
            var tagIds = new Dictionary<Guid, Guid>();
            // TryAdd, not ToDictionary: names are unique case-sensitively, so "Sale" and "sale" can both exist.
            var tagsByName = new Dictionary<string, Guid>();
            foreach (var existing in await dbContext.Tags.Where(t => t.UserId == userId)
                         .Select(t => new { t.Id, t.Name }).ToListAsync(cancellationToken))
            {
                tagsByName.TryAdd(existing.Name.ToLowerInvariant(), existing.Id);
            }
            var tagsAdded = 0;
            foreach (var t in bundle.Tags)
            {
                if (string.IsNullOrWhiteSpace(t.Name) || t.Name.Length > 50) { warnings.Add($"Tag '{t.Name}' skipped: invalid name"); continue; }
                if (!tagsByName.TryGetValue(t.Name.ToLowerInvariant(), out var id))
                {
                    id = Guid.NewGuid();
                    dbContext.Tags.Add(new Tag { Id = id, UserId = userId, Name = t.Name, Color = t.Color.Length <= 7 ? t.Color : "#3B82F6", Weight = t.Weight });
                    tagsByName[t.Name.ToLowerInvariant()] = id;
                    tagsAdded++;
                }
                tagIds[t.Ref] = id;
            }

            var groupIds = new Dictionary<Guid, Guid>();
            // TryAdd, not ToDictionary: names are unique case-sensitively, so "Sale" and "sale" can both exist.
            var groupsByName = new Dictionary<string, Guid>();
            foreach (var existing in await dbContext.ComparisonGroups.Where(g => g.UserId == userId)
                         .Select(g => new { g.Id, g.Name }).ToListAsync(cancellationToken))
            {
                groupsByName.TryAdd(existing.Name.ToLowerInvariant(), existing.Id);
            }
            var groupsAdded = 0;
            foreach (var g in bundle.ComparisonGroups)
            {
                if (string.IsNullOrWhiteSpace(g.Name) || g.Name.Length > 100) { warnings.Add($"Comparison group '{g.Name}' skipped: invalid name"); continue; }
                if (!groupsByName.TryGetValue(g.Name.ToLowerInvariant(), out var id))
                {
                    id = Guid.NewGuid();
                    dbContext.ComparisonGroups.Add(new ComparisonGroup { Id = id, UserId = userId, Name = g.Name, Description = g.Description is null ? null : TextTruncator.Truncate(g.Description, 500, suffix: "") });
                    groupsByName[g.Name.ToLowerInvariant()] = id;
                    groupsAdded++;
                }
                groupIds[g.Ref] = id;
            }

            // --- Stores: create missing, never overwrite an existing config ---
            var storeIds = await dbContext.StoreConfigurations.Where(s => s.UserId == userId)
                .Select(s => s.StoreId).ToListAsync(cancellationToken);
            var knownStores = new HashSet<string>(storeIds, StringComparer.OrdinalIgnoreCase);
            int storesAdded = 0, storesKept = 0;
            foreach (var s in bundle.Stores)
            {
                if (s.StoreId is not null && knownStores.Contains(s.StoreId)) { storesKept++; continue; }
                // A hand-edited file can leave any of these null (System.Text.Json ignores the
                // non-nullable annotations), so each is null-checked before its length.
                if (string.IsNullOrWhiteSpace(s.StoreId) || s.StoreId.Length > 50
                    || string.IsNullOrWhiteSpace(s.Name) || s.Name.Length > 100
                    || s.DomainPatternsJson is not { Length: <= StoreConfigurationConfiguration.DomainPatternsJsonMaxLength }
                    || s.SelectorsJson is not { Length: <= StoreConfigurationConfiguration.SelectorsJsonMaxLength }
                    || s.PriceLocale is not { Length: <= StoreConfigurationConfiguration.PriceLocaleMaxLength })
                {
                    warnings.Add($"Store '{s.StoreId}' skipped: invalid configuration");
                    continue;
                }
                dbContext.StoreConfigurations.Add(new StoreConfiguration
                {
                    Id = Guid.NewGuid(), UserId = userId, StoreId = s.StoreId, Name = s.Name,
                    DomainPatternsJson = s.DomainPatternsJson, SelectorsJson = s.SelectorsJson,
                    PriceLocale = s.PriceLocale, RequiresJavaScript = s.RequiresJavaScript,
                    CurrencyOverride = s.CurrencyOverride, AffiliateParamName = s.AffiliateParamName,
                    AffiliateTag = s.AffiliateTag, CustomUserAgent = s.CustomUserAgent,
                    IsAutoCreated = s.IsAutoCreated
                });
                knownStores.Add(s.StoreId);
                storesAdded++;
            }

            // --- Products ---
            var trackedUrls = await TrackedUrlIndex.LoadAsync(dbContext, userId, cancellationToken);
            var activeAlerts = await dbContext.Alerts.CountAsync(a => a.UserId == userId && a.IsActive, cancellationToken);
            var maxAlerts = alertSettings.Value.MaxAlertsPerUser;
            int productsAdded = 0, productsSkipped = 0, pricePointsAdded = 0, alertsAdded = 0, alertsPaused = 0;
            // File product ref -> product id in this account, for the baskets section.
            var productIds = new Dictionary<Guid, Guid>();

            foreach (var p in bundle.Products)
            {
                var urls = p.Urls.Where(u => IsValidHttpUrl(u.Url) && u.Url.Length <= 2048)
                    .DistinctBy(u => u.Url).ToList();
                if (urls.Count == 0 || string.IsNullOrWhiteSpace(p.Name) || p.Name.Length > 500)
                {
                    warnings.Add($"Product '{p.Name}' skipped: no valid URL or invalid name");
                    continue;
                }
                if (urls.FirstOrDefault(u => trackedUrls.Contains(u.Url)) is { } trackedUrl)
                {
                    // Already tracked: baskets in the file still point at the product that is here.
                    if (p.Ref is { } skippedRef) productIds.TryAdd(skippedRef, trackedUrls.Find(trackedUrl.Url)!.ProductId);
                    productsSkipped++;
                    continue;
                }

                var product = new Product
                {
                    Id = Guid.NewGuid(),
                    UserId = userId,
                    Name = p.Name,
                    ImageUrl = p.ImageUrl is { Length: <= 2048 } img && IsValidHttpUrl(img) ? img : null,
                    CurrentPrice = PositiveOrNull(p.CurrentPrice),
                    PreviousPrice = PositiveOrNull(p.PreviousPrice),
                    Currency = NormalizeCurrency(p.Currency),
                    Status = ParseEnum(p.Status, ProductStatus.Active),
                    IsFavourite = p.IsFavourite,
                    CheckIntervalMinutes = p.CheckIntervalMinutes,
                    ComparisonGroupId = p.ComparisonGroupRef is { } gr && groupIds.TryGetValue(gr, out var gid) ? gid : null,
                    CustomFields = p.CustomFields.Select(f => new CustomField(f.Name, f.Value)).ToList()
                };
                dbContext.Products.Add(product);
                if (p.Ref is { } productRef) productIds.TryAdd(productRef, product.Id);

                var urlIds = new Dictionary<Guid, Guid>();
                foreach (var u in urls)
                {
                    var urlId = Guid.NewGuid();
                    urlIds[u.Ref] = urlId;
                    trackedUrls.Add(u.Url, product.Id, urlId);
                    dbContext.ProductUrls.Add(new ProductUrl
                    {
                        Id = urlId,
                        ProductId = product.Id,
                        Url = u.Url,
                        StoreId = u.StoreId is { Length: <= 100 } sid ? sid : null,
                        CurrentPrice = PositiveOrNull(u.CurrentPrice),
                        Currency = NormalizeCurrency(u.Currency),
                        // Kept so the dispatcher schedules these normally instead of all at once.
                        LastCheckedAt = AsUtc(u.LastCheckedAt),
                        LastSucceededAt = AsUtc(u.LastSucceededAt),
                        Status = ParseEnum(u.Status, ProductUrlStatus.Active),
                        IsOutOfStock = u.IsOutOfStock,
                        Selector = u.Selector is { Length: <= 500 } sel ? sel : null,
                        SelectorType = ParseEnum(u.SelectorType, SelectorType.Auto)
                    });
                }

                // Distinct on the mapped ids: two refs ("Sale", "sale") can resolve to the same tag.
                foreach (var tagId in p.TagRefs.Where(tagIds.ContainsKey).Select(r => tagIds[r]).Distinct())
                    dbContext.ProductTags.Add(new ProductTag { ProductId = product.Id, TagId = tagId });

                foreach (var pp in p.PriceHistory)
                {
                    if (pp.Price <= 0) continue; // same invariant as the parser: a price is > 0
                    dbContext.PricePoints.Add(new PricePoint
                    {
                        Id = Guid.NewGuid(),
                        ProductId = product.Id,
                        ProductUrlId = pp.UrlRef is { } r && urlIds.TryGetValue(r, out var mapped) ? mapped : null,
                        Price = pp.Price,
                        Currency = NormalizeCurrency(pp.Currency),
                        RecordedAt = DateTime.SpecifyKind(pp.RecordedAt, DateTimeKind.Utc)
                    });
                    pricePointsAdded++;
                }

                foreach (var a in p.Alerts)
                {
                    if (!Enum.TryParse<AlertCondition>(a.Condition, ignoreCase: true, out var condition) || a.TargetPrice <= 0)
                    {
                        warnings.Add($"An alert on '{p.Name}' was skipped: unreadable condition or target");
                        continue;
                    }
                    var active = a.Active;
                    if (active && activeAlerts >= maxAlerts)
                    {
                        active = false;
                        alertsPaused++;
                    }
                    if (active) activeAlerts++;

                    dbContext.Alerts.Add(new Alert
                    {
                        Id = Guid.NewGuid(),
                        ProductId = product.Id,
                        UserId = userId,
                        TargetPrice = a.TargetPrice,
                        // A percentage drop starts again from the next price: the file may be old, and
                        // one written before the reference was followed holds the price at creation.
                        ReferencePrice = condition == AlertCondition.PercentDrop ? 0 : a.ReferencePrice,
                        Currency = NormalizeCurrency(a.Currency),
                        Condition = condition,
                        IsActive = active,
                        LastTriggeredAt = AsUtc(a.LastTriggeredAt),
                        TriggerCount = a.TriggerCount,
                        CurrencyIsAssumed = a.CurrencyIsAssumed
                    });
                    alertsAdded++;
                }

                productsAdded++;
            }

            // --- Shipping rates: upsert on host. A rate is a per-host setting, not a collection, so the
            // file's value wins. Each rate runs the PUT validator, so a file can't store what the API refuses. ---
            var shippingRatesRestored = 0;
            if (bundle.ShippingRates is { Count: > 0 })
            {
                var existingRates = await dbContext.ShippingRates.Where(r => r.UserId == userId)
                    .ToDictionaryAsync(r => r.Host, cancellationToken);
                var shippingValidator = new PutShippingRate.Validator();
                foreach (var r in bundle.ShippingRates)
                {
                    // A hand-edited file can leave any member null.
                    var asCommand = new PutShippingRate.Command(r?.Host!, r?.Amount ?? -1m, r?.Currency!, r?.FreeAbove);
                    if (r is null || !shippingValidator.Validate(asCommand).IsValid)
                    {
                        warnings.Add($"Shipping rate for '{r?.Host}' skipped: invalid host, amount or currency");
                        continue;
                    }
                    var host = PutShippingRate.NormalizeHost(r.Host);
                    var currency = r.Currency.ToUpperInvariant();
                    if (existingRates.TryGetValue(host, out var rate))
                    {
                        rate.Update(r.Amount, currency, r.FreeAbove);
                    }
                    else
                    {
                        rate = new ShippingRate { Id = Guid.NewGuid(), UserId = userId, Host = host, Amount = r.Amount, Currency = currency, FreeAbove = r.FreeAbove };
                        dbContext.ShippingRates.Add(rate);
                        existingRates[host] = rate;
                    }
                    shippingRatesRestored++;
                }
            }

            // --- Baskets: reuse by name (case-insensitive) like comparison groups, else create. Items map
            // through the products restored above; an existing basket keeps its quantities. ---
            var basketsRestored = 0;
            int basketAlertsAdded = 0, basketAlertsPaused = 0, basketAlertsSkipped = 0;
            if (bundle.Baskets is { Count: > 0 })
            {
                // Basket alerts have their own active limit (BasketAlertLimit): over it they import paused.
                var activeBasketAlerts = await dbContext.BasketAlerts.CountAsync(a => a.UserId == userId && a.IsActive, cancellationToken);
                var existingBasketAlerts = (await dbContext.BasketAlerts.Where(a => a.UserId == userId)
                        .Select(a => new { a.BasketId, a.TargetTotal, a.Currency, a.Host }).ToListAsync(cancellationToken))
                    .Select(a => (a.BasketId, a.TargetTotal, a.Currency, a.Host)).ToHashSet();
                var basketsByName = new Dictionary<string, Basket>(StringComparer.OrdinalIgnoreCase);
                foreach (var existing in await dbContext.Baskets.Include(b => b.Items)
                             .Where(b => b.UserId == userId).ToListAsync(cancellationToken))
                {
                    basketsByName.TryAdd(existing.Name, existing);
                }

                var itemsSkipped = 0;
                foreach (var b in bundle.Baskets)
                {
                    // A hand-edited file can leave any member null.
                    if (b is null || string.IsNullOrWhiteSpace(b.Name) || b.Name.Length > BasketConfiguration.NameMaxLength)
                    {
                        warnings.Add($"Basket '{b?.Name}' skipped: invalid name");
                        continue;
                    }

                    var created = !basketsByName.TryGetValue(b.Name, out var basket);
                    if (created)
                    {
                        basket = new Basket
                        {
                            Id = Guid.NewGuid(), UserId = userId, Name = b.Name,
                            Description = b.Description is null
                                ? null : TextTruncator.Truncate(b.Description, BasketConfiguration.DescriptionMaxLength, suffix: "")
                        };
                        dbContext.Baskets.Add(basket);
                        basketsByName[b.Name] = basket;
                    }

                    var itemsAdded = 0;
                    foreach (var i in b.Items ?? [])
                    {
                        if (i is null || i.Quantity is < 1 or > AddBasketItems.MaxQuantity || !productIds.TryGetValue(i.ProductRef, out var productId))
                        {
                            itemsSkipped++;
                            continue;
                        }
                        var before = basket!.Items.Count;
                        basket.AddItem(productId, i.Quantity);
                        if (basket.Items.Count > before) itemsAdded++;
                    }

                    foreach (var a in b.Alerts ?? [])
                    {
                        if (a is null || a.TargetTotal <= 0 || a.Host?.Length > ShippingRateConfiguration.HostMaxLength)
                        {
                            basketAlertsSkipped++;
                            continue;
                        }
                        var host = string.IsNullOrWhiteSpace(a.Host) ? null : SiteHost.Normalize(a.Host);
                        var currency = NormalizeCurrency(a.Currency);
                        // Restore only merges: the same alert on the same basket is not added twice.
                        if (!existingBasketAlerts.Add((basket!.Id, a.TargetTotal, currency, host))) continue;

                        var active = a.Active;
                        if (active && activeBasketAlerts >= maxAlerts)
                        {
                            active = false;
                            basketAlertsPaused++;
                        }
                        if (active) activeBasketAlerts++;

                        dbContext.BasketAlerts.Add(new BasketAlert
                        {
                            Id = Guid.NewGuid(), BasketId = basket.Id, UserId = userId,
                            TargetTotal = a.TargetTotal, Currency = currency, Host = host, IsActive = active,
                            LastTriggeredAt = AsUtc(a.LastTriggeredAt), TriggerCount = a.TriggerCount
                        });
                        basketAlertsAdded++;
                    }

                    if (created || itemsAdded > 0) basketsRestored++;
                }

                if (basketAlertsSkipped > 0)
                {
                    warnings.Add($"{basketAlertsSkipped} basket alert(s) were skipped: the target is not above 0 or the store is invalid.");
                }
                if (basketAlertsPaused > 0)
                {
                    warnings.Add($"{basketAlertsPaused} basket alert(s) were imported paused: the account reached its limit of {maxAlerts} active basket alerts.");
                }

                if (itemsSkipped > 0)
                {
                    warnings.Add($"{itemsSkipped} basket item(s) were skipped: the product was not restored or the quantity is outside 1 to {AddBasketItems.MaxQuantity}.");
                }
            }

            if (alertsPaused > 0)
            {
                warnings.Add($"{alertsPaused} alert(s) were imported paused: the account reached its limit of {maxAlerts} active alerts.");
            }

            await dbContext.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);

            logger.LogInformation(
                "Backup imported for user {UserId}: {Added} products added, {Skipped} skipped",
                userId, productsAdded, productsSkipped);

            return new Response(settingsRestored, tagsAdded, groupsAdded, storesAdded, storesKept,
                productsAdded, productsSkipped, pricePointsAdded, alertsAdded, alertsPaused, shippingRatesRestored, basketsRestored, basketAlertsAdded, warnings);
        }

        /// <summary>Runs the same validator as <see cref="UpdateSettings"/>, so a file can't set what the UI couldn't.</summary>
        private static bool ApplySettings(User user, BackupSettings s, List<string> warnings)
        {
            var asCommand = new UpdateSettings.Command(
                s.AffiliatesEnabled, s.DefaultCheckIntervalMinutes, s.PageFetchDelaySeconds, s.ScrapeCacheTtlMinutes,
                AnomalyThresholdPercent: s.AnomalyThresholdPercent, AutoPauseAfterFailures: s.AutoPauseAfterFailures,
                EmailNotificationsEnabled: s.EmailNotificationsEnabled, DisplayCurrency: s.DisplayCurrency,
                ShowLandedPrices: s.ShowLandedPrices);
            var validation = new UpdateSettings.Validator().Validate(asCommand);
            if (!validation.IsValid)
            {
                warnings.Add("Settings were not restored: " + string.Join("; ", validation.Errors.Select(e => e.ErrorMessage)));
                return false;
            }

            user.AffiliatesEnabled = s.AffiliatesEnabled;
            user.DefaultCheckIntervalMinutes = s.DefaultCheckIntervalMinutes;
            user.PageFetchDelaySeconds = s.PageFetchDelaySeconds;
            user.ScrapeCacheTtlMinutes = s.ScrapeCacheTtlMinutes;
            user.AnomalyThresholdPercent = s.AnomalyThresholdPercent;
            user.AutoPauseAfterFailures = s.AutoPauseAfterFailures;
            user.EmailNotificationsEnabled = s.EmailNotificationsEnabled;
            user.DisplayCurrency = string.IsNullOrWhiteSpace(s.DisplayCurrency) ? null : s.DisplayCurrency.ToUpperInvariant();
            user.ShowLandedPrices = s.ShowLandedPrices;
            return true;
        }

        // A hand-edited file can drop the zone, and Npgsql refuses a DateTime of Kind Unspecified.
        private static DateTime? AsUtc(DateTime? value) =>
            value is { } v ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : null;

        private static string NormalizeCurrency(string? code) =>
            code is { Length: 3 } ? code.ToUpperInvariant() : "USD";

        private static T ParseEnum<T>(string? value, T fallback) where T : struct, Enum =>
            Enum.TryParse<T>(value, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed) ? parsed : fallback;

        // A price is > 0 (docs/agent-notes.md § Pricing); anything else is restored as "no price yet".
        private static decimal? PositiveOrNull(decimal? price) => price > 0 ? price : null;
    }

    public static void MapImportBackupEndpoint(this IEndpointRouteBuilder routes) =>
        routes.MapPost("/api/v1/account/backup", async (IMessageBus bus, HttpContext context, CancellationToken ct) =>
        {
            if (!context.Request.HasFormContentType)
                return Results.BadRequest(new { error = "Expected multipart/form-data with the backup file." });

            var form = await context.Request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file is null || file.Length == 0)
                return Results.BadRequest(new { error = "No file uploaded. Include the backup with field name 'file'." });

            BackupBundle? bundle;
            try
            {
                await using var stream = file.OpenReadStream();
                bundle = await JsonSerializer.DeserializeAsync<BackupBundle>(stream, BackupBundle.JsonOptions, ct);
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { error = "The file is not a valid Ophi backup (unreadable JSON)." });
            }
            if (bundle is null)
                return Results.BadRequest(new { error = "The file is not a valid Ophi backup." });

            var result = await bus.InvokeAsync<Response>(new Command(bundle) { UserId = context.User.GetUserId() }, ct);
            return Results.Ok(result);
        })
        .WithName("ImportBackup")
        .WithTags("Account")
        .WithSummary("Restore a backup into this account (merge only)")
        .WithDescription("Adds what the file has that the account doesn't: tags and groups are reused by name, " +
                         "existing stores are kept, products whose URL is already tracked are skipped. " +
                         "Settings are restored only into an account with no products yet. Nothing is deleted or overwritten. Max 25 MB.")
        .Produces<Response>(200)
        .WithMetadata(new RequestSizeLimitAttribute(MaxFileBytes))
        .RequireAuthorization()
        .DisableAntiforgery();
}
