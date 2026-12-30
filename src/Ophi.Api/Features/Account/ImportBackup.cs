using System.IO.Compression;
using System.Text.Json;
using FluentValidation;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Ophi.Api.Common.Exceptions;
using Ophi.Api.Common.Extensions;
using Ophi.Api.Common.Helpers;
using Ophi.Api.Features.Alerts;
using Ophi.Api.Features.Baskets;
using Ophi.Api.Features.Comparisons;
using Ophi.Api.Features.Products;
using Ophi.Api.Features.Settings;
using Ophi.Api.Features.Shipping;
using Ophi.Api.Features.Stores;
using Ophi.Api.Features.Tags;
using Ophi.Domain.Entities;
using Ophi.Domain.Enums;
using Ophi.Domain.Extensions;
using Ophi.Domain.Services;
using Ophi.Infrastructure.Formatting;
using Ophi.Infrastructure.Persistence;
using Ophi.Infrastructure.Persistence.Configurations;
using Ophi.Infrastructure.Scraping.Adapters;
using Ophi.Infrastructure.Settings;
using Wolverine;
using static Ophi.Api.Common.Validators.ProductValidationRules;

namespace Ophi.Api.Features.Account;

/// <summary>
/// Restores an <see cref="ExportBackup"/> file into the caller's account (B-1b).
/// <para>
/// <b>Merge only</b> — never deletes or overwrites: tags and comparison groups are matched by name
/// and reused, an existing store config with the same <c>storeId</c> is kept as it is, and a product
/// with any already-tracked URL is skipped whole (one without a URL: when a product of the same name
/// without a URL exists), and settings are restored only into an account
/// with no products yet. Shipping rates are the exception: they are upserted on host. Baskets are matched by name
/// like comparison groups: an existing basket gains the file's products it lacks and keeps its own quantities.
/// Everything created gets a new ID. Active alerts
/// still count against <see cref="AlertSettings.MaxAlertsPerUser"/>; any beyond it arrive paused.
/// An item the API would refuse is skipped with a warning.
/// One transaction: a failure leaves the account untouched.
/// </para>
/// </summary>
public static class ImportBackup
{
    public const long MaxFileBytes = 25 * 1024 * 1024;

    /// <summary>Cap on a gzipped upload once unpacked.</summary>
    public const long MaxDecompressedBytes = 200 * 1024 * 1024;

    public record Command(BackupBundle Bundle)
    {
        public Guid UserId { get; init; }

        /// <summary>Only report what the restore would do.</summary>
        public bool Preview { get; init; }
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

    private const decimal MaxStoredAmount = 9_999_999_999_999_999.99m; // numeric(18,2)
    private const int PricePointBatch = 2000;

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
                || bundle.Products.Any(p => p is not null && (p.Urls is null || p.PriceHistory is null || p.Alerts is null
                                            || p.TagRefs is null || p.CustomFields is null)))
            {
                throw new ApiException("The backup file is incomplete or damaged.", 400, "MalformedBackup");
            }

            var userId = command.UserId;
            var user = await dbContext.Users.FirstOrDefaultAsync(u => u.Id == userId, cancellationToken)
                ?? throw new NotFoundException("User not found");

            var warnings = new List<string>();
            // Taken first: it serializes this with other imports and adds of the same user.
            await using var tx = await TrackedUrlIndex.LockAsync(dbContext, userId, cancellationToken);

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
            var tagValidator = new CreateTag.Validator();
            foreach (var t in bundle.Tags)
            {
                if (t is null || HasNul(t.Name) || !tagValidator.Validate(new CreateTag.Command(t.Name, null, null)).IsValid)
                {
                    warnings.Add($"Tag '{t?.Name}' skipped: invalid name");
                    continue;
                }
                if (!tagsByName.TryGetValue(t.Name.ToLowerInvariant(), out var id))
                {
                    id = Guid.NewGuid();
                    var color = t.Color;
                    // The hex rule's "$" lets a trailing newline through, which the column does not.
                    if (color is not null && (color.Length > 7 || !tagValidator.Validate(new CreateTag.Command(t.Name, color, null)).IsValid))
                    {
                        warnings.Add($"Tag '{t.Name}' got the default colour: invalid colour");
                        color = null;
                    }
                    dbContext.Tags.Add(new Tag { Id = id, UserId = userId, Name = t.Name, Color = color ?? "#3B82F6", Weight = t.Weight });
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
            var groupValidator = new CreateComparisonGroup.Validator();
            foreach (var g in bundle.ComparisonGroups)
            {
                var description = g?.Description is null ? null : TextTruncator.Truncate(g.Description, 500, suffix: "");
                if (g is null || HasNul(g.Name) || HasNul(description)
                    || !groupValidator.Validate(new CreateComparisonGroup.Command(g.Name, description)).IsValid)
                {
                    warnings.Add($"Comparison group '{g?.Name}' skipped: invalid name or description");
                    continue;
                }
                if (!groupsByName.TryGetValue(g.Name.ToLowerInvariant(), out var id))
                {
                    id = Guid.NewGuid();
                    dbContext.ComparisonGroups.Add(new ComparisonGroup { Id = id, UserId = userId, Name = g.Name, Description = description });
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
                if (s is null)
                {
                    warnings.Add("An empty store entry was skipped");
                    continue;
                }
                if (s.StoreId is not null && knownStores.Contains(s.StoreId)) { storesKept++; continue; }
                // A hand-edited file can leave any of these null (System.Text.Json ignores the
                // non-nullable annotations), so each is null-checked before its length.
                if (string.IsNullOrWhiteSpace(s.StoreId) || s.StoreId.Length > 50
                    || string.IsNullOrWhiteSpace(s.Name) || s.Name.Length > 100
                    || s.DomainPatternsJson is not { Length: <= StoreConfigurationConfiguration.DomainPatternsJsonMaxLength }
                    || s.SelectorsJson is not { Length: <= StoreConfigurationConfiguration.SelectorsJsonMaxLength }
                    || s.PriceLocale is not { Length: <= StoreConfigurationConfiguration.PriceLocaleMaxLength }
                    || new[] { s.StoreId, s.Name, s.DomainPatternsJson, s.SelectorsJson, s.PriceLocale,
                        s.AffiliateParamName, s.AffiliateTag, s.CustomUserAgent }.Any(HasNul)
                    || !IsUsableStore(s))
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
            // Products without a URL have no URL to match, so they match by name. Read before anything is
            // added, so two of the same name in one file are both restored.
            var urlless = (await dbContext.Products.Where(p => p.UserId == userId && !p.ProductUrls.Any())
                    .Select(p => new { p.Id, p.Name }).ToListAsync(cancellationToken))
                .GroupBy(p => p.Name, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.Ordinal);
            var activeAlerts = await dbContext.Alerts.CountAsync(a => a.UserId == userId && a.IsActive, cancellationToken);
            var maxAlerts = alertSettings.Value.MaxAlertsPerUser;
            int productsAdded = 0, productsSkipped = 0, pricePointsAdded = 0, alertsAdded = 0, alertsPaused = 0;
            int pricePointsSkipped = 0, unsavedPricePoints = 0;
            // File product ref -> product id in this account, for the baskets section.
            var productIds = new Dictionary<Guid, Guid>();
            var productValidator = new CreateProduct.Validator();
            var alertValidator = new CreateAlert.Validator();

            foreach (var p in bundle.Products)
            {
                if (p is null)
                {
                    warnings.Add("An empty product entry was skipped");
                    continue;
                }

                var fileUrls = p.Urls.Where(u => u is not null).ToList();
                if (fileUrls.Count < p.Urls.Count)
                    warnings.Add($"An empty URL entry of '{p.Name}' was skipped");
                var urls = fileUrls.Where(u => !HasNul(u.Url) && IsValidHttpUrl(u.Url) && u.Url.Length <= ProductUrlConfiguration.UrlMaxLength)
                    .DistinctBy(u => u.Url).ToList();
                var currency = string.IsNullOrEmpty(p.Currency) ? "USD" : p.Currency.ToUpperInvariant();
                if ((urls.Count == 0 && fileUrls.Count > 0) || HasNul(p.Name) || !IsCurrencyCode(currency)
                    || !productValidator.Validate(new CreateProduct.Command(p.Name, null, currency)).IsValid)
                {
                    warnings.Add($"Product '{p.Name}' skipped: no valid URL, or invalid name or currency");
                    continue;
                }

                Guid? existingId = null;
                if (urls.Count == 0)
                {
                    if (urlless.TryGetValue(p.Name, out var sameName)) existingId = sameName;
                }
                else if (urls.FirstOrDefault(u => trackedUrls.Contains(u.Url)) is { } trackedUrl)
                {
                    existingId = trackedUrls.Find(trackedUrl.Url)!.ProductId;
                }
                if (existingId is { } existing)
                {
                    // Already here: baskets in the file still point at the product that is here.
                    if (p.Ref is { } skippedRef) productIds.TryAdd(skippedRef, existing);
                    productsSkipped++;
                    continue;
                }

                var categories = urls.Select(u => ParseCategory(u.LastErrorCategory)).ToList();
                var status = ParseEnum(p.Status, ProductStatus.Active);
                // An error with no known cause could never be retried by the worker.
                if (status == ProductStatus.Error && categories.All(c => c is null))
                    status = ProductStatus.Active;

                var interval = p.CheckIntervalMinutes;
                if (interval is < CheckIntervalMinutesMin or > CheckIntervalMinutesMax)
                {
                    warnings.Add($"'{p.Name}' got the default check interval: {interval} minutes is out of range");
                    interval = null;
                }

                var product = new Product
                {
                    Id = Guid.NewGuid(),
                    UserId = userId,
                    Name = p.Name,
                    ImageUrl = p.ImageUrl is { Length: <= ProductConfiguration.ImageUrlMaxLength } img && !HasNul(img) && IsValidHttpUrl(img) ? img : null,
                    CurrentPrice = StoredAmount(p.CurrentPrice),
                    PreviousPrice = StoredAmount(p.PreviousPrice),
                    Currency = currency,
                    Status = status,
                    IsFavourite = p.IsFavourite,
                    CheckIntervalMinutes = interval,
                    ComparisonGroupId = p.ComparisonGroupRef is { } gr && groupIds.TryGetValue(gr, out var gid) ? gid : null,
                    CustomFields = ValidCustomFields(p, warnings)
                };
                dbContext.Products.Add(product);
                if (p.Ref is { } productRef) productIds.TryAdd(productRef, product.Id);

                var urlIds = new Dictionary<Guid, Guid>();
                var createdAt = DateTime.UtcNow;
                for (var index = 0; index < urls.Count; index++)
                {
                    var u = urls[index];
                    var category = categories[index];
                    var urlId = Guid.NewGuid();
                    urlIds[u.Ref] = urlId;
                    trackedUrls.Add(u.Url, product.Id, urlId);
                    dbContext.ProductUrls.Add(new ProductUrl
                    {
                        Id = urlId,
                        // The first URL is the primary one. A microsecond is what timestamptz keeps.
                        CreatedAt = createdAt.AddTicks(index * TimeSpan.TicksPerMicrosecond),
                        ProductId = product.Id,
                        Url = u.Url,
                        StoreId = u.StoreId is { Length: <= 100 } sid && !HasNul(sid) ? sid : null,
                        CurrentPrice = StoredAmount(u.CurrentPrice),
                        Currency = IsCurrencyCode(u.Currency) ? u.Currency.ToUpperInvariant() : currency,
                        // Kept so the dispatcher schedules these normally instead of all at once.
                        LastCheckedAt = AsUtc(u.LastCheckedAt),
                        LastSucceededAt = AsUtc(u.LastSucceededAt),
                        LastErrorCategory = category,
                        // The two are set together; the original text is not in the file.
                        LastError = category is null ? null : "Restored from a backup; not checked since",
                        Status = ParseEnum(u.Status, ProductUrlStatus.Active),
                        IsOutOfStock = u.IsOutOfStock,
                        Selector = u.Selector is { Length: <= 500 } sel && !HasNul(sel) ? sel : null,
                        SelectorType = ParseEnum(u.SelectorType, SelectorType.Auto)
                    });
                }

                // Distinct on the mapped ids: two refs ("Sale", "sale") can resolve to the same tag.
                foreach (var tagId in p.TagRefs.Where(tagIds.ContainsKey).Select(r => tagIds[r]).Distinct())
                    dbContext.ProductTags.Add(new ProductTag { ProductId = product.Id, TagId = tagId });

                foreach (var a in p.Alerts)
                {
                    if (a is null || !Enum.TryParse<AlertCondition>(a.Condition, ignoreCase: true, out var condition)
                        || !Enum.IsDefined(condition) || StoredAmount(a.TargetPrice) is not { } target || !IsCurrencyCode(a.Currency)
                        || !alertValidator.Validate(new CreateAlert.Command(product.Id, target, condition.ToApiString())).IsValid)
                    {
                        warnings.Add($"An alert on '{p.Name}' was skipped: unreadable condition, target or currency");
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
                        TargetPrice = target,
                        // A percentage drop starts again from the next price: the file may be old, and
                        // one written before the reference was followed holds the price at creation.
                        ReferencePrice = condition == AlertCondition.PercentDrop ? 0 : StoredAmount(a.ReferencePrice) ?? 0,
                        Currency = a.Currency.ToUpperInvariant(),
                        Condition = condition,
                        IsActive = active,
                        LastTriggeredAt = AsUtc(a.LastTriggeredAt),
                        TriggerCount = a.TriggerCount,
                        CurrencyIsAssumed = a.CurrencyIsAssumed,
                        InStockOnly = a.InStockOnly
                    });
                    alertsAdded++;
                }

                // Last: a batch save clears the tracker, so nothing above is held with the history.
                foreach (var pp in p.PriceHistory)
                {
                    if (pp is null || StoredAmount(pp.Price) is not { } price || !IsCurrencyCode(pp.Currency))
                    {
                        pricePointsSkipped++;
                        continue;
                    }
                    pricePointsAdded++;
                    if (command.Preview) continue;

                    dbContext.PricePoints.Add(new PricePoint
                    {
                        Id = Guid.NewGuid(),
                        ProductId = product.Id,
                        ProductUrlId = pp.UrlRef is { } r && urlIds.TryGetValue(r, out var mapped) ? mapped : null,
                        Price = price,
                        Currency = pp.Currency.ToUpperInvariant(),
                        RecordedAt = DateTime.SpecifyKind(pp.RecordedAt, DateTimeKind.Utc)
                    });

                    if (++unsavedPricePoints >= PricePointBatch)
                    {
                        // Same transaction. Without the clear the tracker (and every Product.PriceHistory)
                        // holds the whole file, and each save scans it.
                        await dbContext.SaveChangesAsync(cancellationToken);
                        dbContext.ChangeTracker.Clear();
                        unsavedPricePoints = 0;
                    }
                }

                productsAdded++;
            }

            if (pricePointsSkipped > 0)
                warnings.Add($"{pricePointsSkipped} price point(s) were skipped: unreadable price or currency");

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
                    if (r is null || HasNul(r.Host) || !IsCurrencyCode(r.Currency) || !shippingValidator.Validate(asCommand).IsValid)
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
                var basketValidator = new CreateBasket.Validator();
                var basketAlertValidator = new CreateBasketAlert.Validator();
                foreach (var b in bundle.Baskets)
                {
                    // A hand-edited file can leave any member null.
                    var description = b?.Description is null
                        ? null : TextTruncator.Truncate(b.Description, BasketConfiguration.DescriptionMaxLength, suffix: "");
                    if (b is null || HasNul(b.Name) || HasNul(description)
                        || !basketValidator.Validate(new CreateBasket.Command(b.Name, description)).IsValid)
                    {
                        warnings.Add($"Basket '{b?.Name}' skipped: invalid name or description");
                        continue;
                    }

                    var created = !basketsByName.TryGetValue(b.Name, out var basket);
                    if (created)
                    {
                        basket = new Basket { Id = Guid.NewGuid(), UserId = userId, Name = b.Name, Description = description };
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
                        if (a is null || StoredAmount(a.TargetTotal) is not { } total || HasNul(a.Host) || !IsCurrencyCode(a.Currency)
                            || !basketAlertValidator.Validate(new CreateBasketAlert.Command(basket!.Id, total, a.Host)).IsValid)
                        {
                            basketAlertsSkipped++;
                            continue;
                        }
                        var host = string.IsNullOrWhiteSpace(a.Host) ? null : SiteHost.Normalize(a.Host);
                        var currency = a.Currency.ToUpperInvariant();
                        // Restore only merges: the same alert on the same basket is not added twice.
                        if (!existingBasketAlerts.Add((basket!.Id, total, currency, host))) continue;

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
                            TargetTotal = total, Currency = currency, Host = host, IsActive = active,
                            LastTriggeredAt = AsUtc(a.LastTriggeredAt), TriggerCount = a.TriggerCount
                        });
                        basketAlertsAdded++;
                    }

                    if (created || itemsAdded > 0) basketsRestored++;
                }

                if (basketAlertsSkipped > 0)
                {
                    warnings.Add($"{basketAlertsSkipped} basket alert(s) were skipped: the target, currency or store is invalid.");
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

            if (command.Preview)
            {
                // Wolverine saves this context after the handler. The transaction rolls back when it is disposed.
                dbContext.ChangeTracker.Clear();
            }
            else
            {
                await dbContext.SaveChangesAsync(cancellationToken);
                if (tx is not null)
                    await tx.CommitAsync(cancellationToken);
            }

            logger.LogInformation(
                "Backup {Action} for user {UserId}: {Added} products added, {Skipped} skipped",
                command.Preview ? "previewed" : "imported", userId, productsAdded, productsSkipped);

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

        private static bool HasNul(string? value) => value?.Contains('\0') == true;

        private static bool IsCurrencyCode(string? code) => code is { Length: 3 } && code.All(char.IsAsciiLetter);

        private static T ParseEnum<T>(string? value, T fallback) where T : struct, Enum =>
            Enum.TryParse<T>(value, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed) ? parsed : fallback;

        private static ScrapeErrorCategory? ParseCategory(string? value) =>
            ParseEnum(value, ScrapeErrorCategory.None) is var category && category == ScrapeErrorCategory.None
                ? null : category;

        // A price is > 0 (docs/agent-notes.md § Pricing) and must fit the column, which rounds to 2 decimals.
        private static decimal? StoredAmount(decimal? amount) =>
            amount is { } a && Math.Round(a, 2, MidpointRounding.AwayFromZero) is > 0 and <= MaxStoredAmount and var rounded
                ? rounded : null;

        /// <summary>The product slices' custom field rules, one field at a time, so one bad field costs only itself.</summary>
        private static List<CustomField> ValidCustomFields(BackupProduct product, List<string> warnings)
        {
            var validator = new CreateProduct.Validator();
            var accepted = new List<CustomFieldDto>();
            var skipped = 0;
            foreach (var f in product.CustomFields)
            {
                if (f is { Name: not null, Value: not null } && !HasNul(f.Name) && !HasNul(f.Value)
                    && validator.Validate(new CreateProduct.Command("x", CustomFields: [.. accepted, new(f.Name, f.Value)])).IsValid)
                {
                    accepted.Add(new CustomFieldDto(f.Name, f.Value));
                }
                else
                {
                    skipped++;
                }
            }
            if (skipped > 0)
                warnings.Add($"{skipped} custom field(s) of '{product.Name}' were skipped: invalid or repeated");
            return accepted.Select(f => new CustomField(f.Name, f.Value)).ToList();
        }

        /// <summary>
        /// The store slices' rules. A store the app made itself may have no selectors (affiliate-only:
        /// "[]" and "{}", or an analysis that found no image), so it only has to be readable.
        /// </summary>
        private static bool IsUsableStore(BackupStore s)
        {
            string[]? domains;
            StoreSelectorConfig? selectors = null;
            try
            {
                domains = JsonSerializer.Deserialize<string[]>(s.DomainPatternsJson);
                if (!(s.IsAutoCreated && s.SelectorsJson == "{}"))
                {
                    selectors = JsonSerializer.Deserialize<StoreSelectorConfig>(s.SelectorsJson);
                    if (selectors is null) return false;
                }
            }
            catch (JsonException)
            {
                return false;
            }

            if (domains is null || (s.CurrencyOverride is not null && !IsCurrencyCode(s.CurrencyOverride)))
                return false;
            if (s.IsAutoCreated)
                return true;

            try
            {
                StoreValidationHelper.ValidatePriceLocale(s.PriceLocale);
            }
            catch (ApiException)
            {
                return false;
            }

            var dto = new StoreSelectorDto(selectors!.PriceSelectors, selectors.NameSelectors, selectors.ImageSelectors,
                selectors.PriceRegexPatterns, selectors.ImageRegexPatterns,
                selectors.PriceJsonPaths, selectors.NameJsonPaths, selectors.ImageJsonPaths);
            return new StoreFieldsValidator().Validate(new StoreFields(domains, dto, s.CurrencyOverride)).IsValid;
        }
    }

    private sealed record StoreFields(string[] DomainPatterns, StoreSelectorDto Selectors, string? CurrencyOverride);

    private sealed class StoreFieldsValidator : AbstractValidator<StoreFields>
    {
        public StoreFieldsValidator()
        {
            RuleFor(x => x.DomainPatterns).MustBeValidDomainPatterns();
            RuleFor(x => x.Selectors).MustBeValidSelectors();
            RuleFor(x => x.CurrencyOverride).MustBeCurrencyCode();
        }
    }

    public static void MapImportBackupEndpoint(this IEndpointRouteBuilder routes) =>
        routes.MapPost("/api/v1/account/backup", async (IMessageBus bus, HttpContext context, CancellationToken ct, bool preview = false) =>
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
                await using var upload = file.OpenReadStream();
                var magic = new byte[2];
                var gzipped = await upload.ReadAtLeastAsync(magic, 2, throwOnEndOfStream: false, ct) == 2
                    && magic is [0x1F, 0x8B];
                upload.Position = 0;
                await using var stream = gzipped
                    ? new CappedReadStream(new GZipStream(upload, CompressionMode.Decompress), MaxDecompressedBytes)
                    : upload;
                bundle = await JsonSerializer.DeserializeAsync<BackupBundle>(stream, BackupBundle.JsonOptions, ct);
            }
            catch (BackupTooLargeException)
            {
                return Results.Json(
                    new { error = $"The backup unpacks to more than {MaxDecompressedBytes / (1024 * 1024)} MB." },
                    statusCode: StatusCodes.Status413PayloadTooLarge);
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException)
            {
                return Results.BadRequest(new { error = "The file is not a valid Ophi backup (unreadable JSON)." });
            }
            if (bundle is null)
                return Results.BadRequest(new { error = "The file is not a valid Ophi backup." });

            var result = await bus.InvokeAsync<Response>(new Command(bundle) { UserId = context.User.GetUserId(), Preview = preview }, ct);
            return Results.Ok(result);
        })
        .WithName("ImportBackup")
        .WithTags("Account")
        .WithSummary("Restore a backup into this account (merge only)")
        .WithDescription("Adds what the file has that the account doesn't: tags and groups are reused by name, " +
                         "existing stores are kept, products whose URL is already tracked are skipped. " +
                         "Settings are restored only into an account with no products yet. Nothing is deleted or overwritten. Max 25 MB; a gzipped file may unpack to 200 MB. " +
                         "An item the API would refuse is skipped and listed in warnings. " +
                         "With ?preview=true nothing is saved: the response says what a restore would do.")
        .Produces<Response>(200)
        .WithMetadata(new RequestSizeLimitAttribute(MaxFileBytes))
        .RequireAuthorization()
        .DisableAntiforgery();
}
