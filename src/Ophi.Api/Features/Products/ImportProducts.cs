using System.Globalization;
using System.Text;
using CsvHelper;
using CsvHelper.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Ophi.Api.Common.Extensions;
using Ophi.Api.Common.Helpers;
using static Ophi.Api.Common.Validators.ProductValidationRules;
using Ophi.Domain.Entities;
using Ophi.Domain.Enums;
using Ophi.Domain.Messages.Commands;
using Ophi.Infrastructure.Formatting;
using Ophi.Infrastructure.Persistence;
using Ophi.Infrastructure.Persistence.Configurations;
using Ophi.Infrastructure.Settings;
using Wolverine;

namespace Ophi.Api.Features.Products;

public static class ImportProducts
{
    /// <summary>About 30,000 rows; the general body limit would refuse a large watchlist.</summary>
    public const long MaxFileBytes = 5 * 1024 * 1024;

    public static void MapImportProductsEndpoint(this IEndpointRouteBuilder routes)
    {
        routes.MapPost("/api/v1/products/import", async (IMessageBus bus, HttpContext context, CancellationToken ct, bool preview = false) =>
        {
            var userId = context.User.GetUserId();

            if (!context.Request.HasFormContentType)
                return Results.BadRequest(new { error = "Expected multipart/form-data with a CSV file." });

            var form = await context.Request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file is null || file.Length == 0)
                return Results.BadRequest(new { error = "No file uploaded. Include a CSV file with field name 'file'." });

            List<ImportRow> rows;
            try
            {
                rows = await ParseCsvAsync(file.OpenReadStream(), ct);
            }
            catch (MissingUrlColumnException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (EmptyCsvException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (UnclosedQuoteException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }

            var result = await bus.InvokeAsync<ImportResponse>(new Command(rows) { UserId = userId, Preview = preview }, ct);
            return Results.Ok(result);
        })
        .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(MaxFileBytes))
        .WithName("ImportProducts")
        .WithTags("Products")
        .WithSummary("Import products from CSV")
        .WithDescription("Bulk import products from a CSV file. Required column: 'url'. Optional columns: 'name', 'target_price' (no thousands separators), 'currency' (3 letters), 'tags'. A 'url' cell may hold several URLs of one product, separated by ' | '. Duplicate URLs are skipped. Enqueues scrape jobs for new products. With ?preview=true nothing is saved: the response says what an import would do.")
        .Produces<ImportResponse>(200)
        .RequireAuthorization()
        .DisableAntiforgery();
    }

    private const decimal MaxStoredAmount = 9_999_999_999_999_999.99m; // numeric(18,2)

    public record ImportResponse(int Added, int Skipped, List<string> Errors);

    public record ImportRow(int LineNumber, string Url, string? Name, decimal? TargetPrice, string? Tags,
        string? InvalidTargetPrice = null, string? Currency = null);

    public record Command(IReadOnlyList<ImportRow> Rows)
    {
        public Guid UserId { get; init; }

        /// <summary>Only report what the import would do.</summary>
        public bool Preview { get; init; }
    }

    internal sealed class MissingUrlColumnException(string message) : Exception(message);
    internal sealed class EmptyCsvException(string message) : Exception(message);
    internal sealed class UnclosedQuoteException(string message) : Exception(message);

    /// <summary>
    /// Reads a CSV stream and returns the rows. Header names are case-insensitive and trimmed.
    /// The <c>url</c> column is required; <c>name</c>, <c>target_price</c>, <c>currency</c>, and <c>tags</c> are optional.
    /// Fields are split on ';' when the header line has more of them than ',' (European spreadsheets).
    /// Throws <see cref="UnclosedQuoteException"/> for a quoted field that never ends,
    /// <see cref="EmptyCsvException"/> when there is no header line and
    /// <see cref="MissingUrlColumnException"/> when the header has no <c>url</c> column.
    /// </summary>
    internal static async Task<List<ImportRow>> ParseCsvAsync(Stream stream, CancellationToken ct)
    {
        var text = await ReadTextAsync(stream, ct);
        var header = text.AsSpan();
        if (header.IndexOfAny('\r', '\n') is var end and >= 0)
            header = header[..end];
        var delimiter = header.Count(';') > header.Count(',') ? ';' : ',';
        ThrowOnUnclosedQuote(text, delimiter);

        var config = new CsvConfiguration(CultureInfo.InvariantCulture)
        {
            Delimiter = delimiter.ToString(),
            PrepareHeaderForMatch = args => args.Header.Trim().ToLowerInvariant(),
            HeaderValidated = null,
            MissingFieldFound = null,
            BadDataFound = null,
            TrimOptions = TrimOptions.Trim,
        };

        using var reader = new StringReader(text);
        using var csv = new CsvReader(reader, config);

        if (!await csv.ReadAsync())
            throw new EmptyCsvException("CSV file is empty.");

        csv.ReadHeader();
        var headers = csv.HeaderRecord ?? [];
        var normalized = headers.Select(h => h.Trim().ToLowerInvariant()).ToList();
        if (!normalized.Contains("url"))
            throw new MissingUrlColumnException("CSV must contain a 'url' column.");

        var rows = new List<ImportRow>();
        while (await csv.ReadAsync())
        {
            ct.ThrowIfCancellationRequested();

            // CsvReader.Parser.Row is 1-based and includes the header row, matching the
            // line-number reporting users expect when looking at their CSV.
            var lineNumber = csv.Parser.Row;
            var url = csv.GetField("url")?.Trim() ?? "";

            var name = ExportProducts.RestoreText(TryGetTrimmedField(csv, "name"));
            var tags = ExportProducts.RestoreText(TryGetTrimmedField(csv, "tags"));
            var currency = TryGetTrimmedField(csv, "currency");

            decimal? targetPrice = null;
            string? invalidTargetPrice = null;
            var priceText = TryGetTrimmedField(csv, "target_price");
            if (!string.IsNullOrEmpty(priceText))
            {
                // No thousands separators: "49,99" would otherwise read as 4999.
                if (decimal.TryParse(priceText, NumberStyles.Number & ~NumberStyles.AllowThousands,
                        CultureInfo.InvariantCulture, out var p))
                    targetPrice = p;
                else
                    invalidTargetPrice = priceText;
            }

            rows.Add(new ImportRow(lineNumber, url, name, targetPrice, tags, invalidTargetPrice, currency));
        }

        return rows;
    }

    /// <summary>UTF-8 (or what a byte order mark says); other bytes are Windows-1252, as Excel saves.</summary>
    private static async Task<string> ReadTextAsync(Stream stream, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, ct);
        try
        {
            buffer.Position = 0;
            using var utf8 = new StreamReader(buffer, new UTF8Encoding(false, throwOnInvalidBytes: true), leaveOpen: true);
            return await utf8.ReadToEndAsync(ct);
        }
        catch (DecoderFallbackException)
        {
            return CodePagesEncodingProvider.Instance.GetEncoding(1252)!.GetString(buffer.ToArray());
        }
    }

    // CsvReader reads an unclosed quote to the end of the file, so the rows after it vanish silently.
    // A quote opens a field only at its start; anywhere else it is text.
    private static void ThrowOnUnclosedQuote(string text, char delimiter)
    {
        var line = 1;
        var fieldStart = true;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (fieldStart && c == '"')
            {
                var openedOn = line;
                for (i++; i < text.Length; i++)
                {
                    if (text[i] == '\n') line++;
                    if (text[i] != '"') continue;
                    if (i + 1 < text.Length && text[i + 1] == '"') { i++; continue; }
                    break;
                }

                // A quote that "closes" lines later, in the middle of a field, is a stray one too.
                var next = i + 1;
                while (next < text.Length && text[next] == ' ') next++;
                var closed = i < text.Length
                    && (line == openedOn || next >= text.Length || text[next] == delimiter || text[next] is '\r' or '\n');
                if (!closed)
                    throw new UnclosedQuoteException($"The quote opened on line {openedOn} is never closed.");
                fieldStart = false;
                continue;
            }

            if (c == '\n') line++;
            fieldStart = c == delimiter || c == '\n' || (fieldStart && c is ' ' or '\t');
        }
    }

    private static string? TryGetTrimmedField(CsvReader csv, string name)
    {
        if (!csv.HeaderRecord!.Any(h => string.Equals(h.Trim(), name, StringComparison.OrdinalIgnoreCase)))
            return null;
        var value = csv.GetField(name);
        return string.IsNullOrEmpty(value) ? null : value.Trim();
    }

    public class Handler(OphiDbContext dbContext, IMessageBus messageBus, IOptions<AlertSettings> alertSettings, ILogger<Handler> logger)
    {
        public async Task<ImportResponse> Handle(Command command, CancellationToken cancellationToken)
        {
            await using var transaction = await TrackedUrlIndex.LockAsync(dbContext, command.UserId, cancellationToken);
            var existingUrls = await TrackedUrlIndex.LoadAsync(dbContext, command.UserId, cancellationToken);

            // TryAdd, not ToDictionary: names are unique case-sensitively, so "Sale" and "sale" can both exist.
            var existingTags = new Dictionary<string, Guid>();
            foreach (var tag in await dbContext.Tags.Where(t => t.UserId == command.UserId)
                         .Select(t => new { t.Id, t.Name }).ToListAsync(cancellationToken))
            {
                existingTags.TryAdd(tag.Name.ToLowerInvariant(), tag.Id);
            }

            // The per-user active-alert cap holds here as in CreateAlert and ImportBackup: targets
            // beyond it are imported as paused alerts, not dropped.
            var activeAlerts = await dbContext.Alerts.CountAsync(a => a.UserId == command.UserId && a.IsActive, cancellationToken);
            var maxAlerts = alertSettings.Value.MaxAlertsPerUser;
            var alertsPaused = 0;

            var added = 0;
            var skipped = 0;
            var errors = new List<string>();
            var scrapeQueue = new List<Guid>();

            foreach (var row in command.Rows)
            {
                // ExportProducts joins a product's URLs into one cell.
                var urls = row.Url.Split(" | ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (urls.Length == 0)
                {
                    errors.Add($"Line {row.LineNumber}: empty URL");
                    continue;
                }

                if (urls.FirstOrDefault(u => !IsValidHttpUrl(u)) is { } invalidUrl)
                {
                    errors.Add($"Line {row.LineNumber}: invalid URL '{invalidUrl}'");
                    continue;
                }

                // Postgres text cannot hold NUL; one such row would fail the whole file.
                if (urls.Append(row.Name).Append(row.Tags).Append(row.Currency).Any(v => v?.Contains('\0') == true))
                {
                    errors.Add($"Line {row.LineNumber}: contains a NUL character");
                    continue;
                }

                if (existingUrls.Contains(urls[0]))
                {
                    skipped++;
                    continue;
                }

                // Every row is saved in one SaveChanges, so a value over its varchar bound would
                // fail the whole import on Postgres (SQLite ignores the bound). Reject the row instead.
                var tagNames = string.IsNullOrEmpty(row.Tags)
                    ? []
                    : row.Tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

                if (OverColumnLimit(row, urls, tagNames) is { } limitError)
                {
                    errors.Add($"Line {row.LineNumber}: {limitError}");
                    continue;
                }

                if (row.InvalidTargetPrice is not null)
                {
                    errors.Add($"Line {row.LineNumber}: target_price '{row.InvalidTargetPrice}' is not a number (use a '.' for decimals and no thousands separators)");
                    continue;
                }

                if (row.TargetPrice > MaxStoredAmount)
                {
                    errors.Add($"Line {row.LineNumber}: target_price is too large");
                    continue;
                }

                // Compared as stored: the column rounds to 2 decimals, so 0.001 would become 0.
                if (row.TargetPrice is { } target && Math.Round(target, 2, MidpointRounding.AwayFromZero) <= 0)
                {
                    errors.Add($"Line {row.LineNumber}: target_price must be greater than 0");
                    continue;
                }

                if (!string.IsNullOrEmpty(row.Currency) && !(row.Currency.Length == 3 && row.Currency.All(char.IsAsciiLetter)))
                {
                    errors.Add($"Line {row.LineNumber}: currency '{row.Currency}' is not a 3-letter code");
                    continue;
                }

                var currency = string.IsNullOrEmpty(row.Currency) ? "USD" : row.Currency.ToUpperInvariant();
                var name = string.IsNullOrEmpty(row.Name) ? Product.PlaceholderName : row.Name;

                var product = new Product
                {
                    Id = Guid.NewGuid(),
                    UserId = command.UserId,
                    Name = name,
                    Currency = currency,
                    Status = name == Product.PlaceholderName ? ProductStatus.Pending : ProductStatus.Active
                };

                dbContext.Products.Add(product);

                foreach (var url in urls)
                {
                    // Also drops a URL the row repeats, or one another product already tracks.
                    if (existingUrls.Contains(url)) continue;

                    var productUrl = new ProductUrl
                    {
                        Id = Guid.NewGuid(),
                        ProductId = product.Id,
                        Url = url,
                        Currency = currency,
                        SelectorType = SelectorType.Auto
                    };
                    dbContext.ProductUrls.Add(productUrl);
                    existingUrls.Add(url, product.Id, productUrl.Id);
                    scrapeQueue.Add(productUrl.Id);
                }

                if (row.TargetPrice.HasValue)
                {
                    var active = activeAlerts < maxAlerts;
                    if (active) activeAlerts++;
                    else alertsPaused++;

                    dbContext.Alerts.Add(new Alert
                    {
                        Id = Guid.NewGuid(),
                        ProductId = product.Id,
                        UserId = command.UserId,
                        Condition = AlertCondition.Below,
                        TargetPrice = row.TargetPrice.Value,
                        Currency = currency,
                        CurrencyIsAssumed = string.IsNullOrEmpty(row.Currency),
                        IsActive = active
                    });
                }

                foreach (var tagName in tagNames)
                {
                    var key = tagName.ToLowerInvariant();
                    if (!existingTags.TryGetValue(key, out var tagId))
                    {
                        var newTag = new Tag
                        {
                            Id = Guid.NewGuid(),
                            UserId = command.UserId,
                            Name = tagName
                        };
                        dbContext.Tags.Add(newTag);
                        tagId = newTag.Id;
                        existingTags[key] = tagId;
                    }

                    dbContext.ProductTags.Add(new ProductTag
                    {
                        ProductId = product.Id,
                        TagId = tagId
                    });
                }

                added++;
            }

            if (alertsPaused > 0)
                errors.Add($"{alertsPaused} alert(s) were imported paused: the account reached its limit of {maxAlerts} active alerts.");

            if (command.Preview)
            {
                // Wolverine saves this context after the handler. The transaction rolls back when it is disposed.
                dbContext.ChangeTracker.Clear();
                return new ImportResponse(added, skipped, errors);
            }

            if (added > 0)
            {
                await dbContext.SaveChangesAsync(cancellationToken);
                // Before the publishes: the worker must see the rows.
                if (transaction is not null)
                    await transaction.CommitAsync(cancellationToken);

                foreach (var productUrlId in scrapeQueue)
                    await messageBus.PublishAsync(new ScrapeProductUrlCommand(productUrlId));
            }

            logger.LogInformation("Product import for user {UserId}: {Added} added, {Skipped} skipped, {Errors} errors",
                command.UserId, added, skipped, errors.Count);

            return new ImportResponse(added, skipped, errors);
        }

        private static string? OverColumnLimit(ImportRow row, string[] urls, string[] tagNames)
        {
            if (urls.Any(u => u.Length > ProductUrlConfiguration.UrlMaxLength))
                return $"URL longer than {ProductUrlConfiguration.UrlMaxLength} characters";
            if (row.Name?.Length > ProductConfiguration.NameMaxLength)
                return $"name longer than {ProductConfiguration.NameMaxLength} characters";
            if (tagNames.FirstOrDefault(t => t.Length > TagConfiguration.NameMaxLength) is { } longTag)
                return $"tag '{TextTruncator.Truncate(longTag, 21)}' longer than {TagConfiguration.NameMaxLength} characters";
            return null;
        }
    }
}
