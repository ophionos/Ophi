using System.Data.Common;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Ophi.Api.Features.Products;
using Ophi.Api.Features.Scraping;
using Ophi.Domain.Entities;
using Ophi.Infrastructure.Persistence;
using Ophi.TestHelpers;

namespace Ophi.Postgres.Tests;

/// <summary>Index shape and query plans that keep the database's reads and writes small.</summary>
[Collection("Postgres")]
public class ScrapeWriteTuningTests(PostgresFixture fixture)
{
    [Fact]
    public async Task Migrations_ShapeScrapeIndexes_ForSmallWrites()
    {
        var indexes = await QueryAsync(
            """SELECT indexname || ' ' || indexdef FROM pg_indexes WHERE tablename IN ('ProductUrls','ScrapeLogs','PricePoints')""");
        var options = await QueryAsync(
            """SELECT coalesce(array_to_string(reloptions, ','), '') FROM pg_class WHERE relname = 'ProductUrls'""");

        indexes.Should().NotContain(i => i.StartsWith("IX_ProductUrls_LastCheckedAt "));
        indexes.Should().NotContain(i => i.StartsWith("IX_ScrapeLogs_StoreDomain_CreatedAt "));
        indexes.Should().Contain(i => i.StartsWith("IX_ScrapeLogs_ProductUrlId "));
        indexes.Should().Contain(i => i.StartsWith("IX_PricePoints_ProductId_Price "));
        indexes.Should().ContainSingle(i => i.StartsWith("IX_PricePoints_ProductUrlId_RecordedAt "))
            .Which.Should().EndWith("""INCLUDE ("Price", "Currency")""");
        options.Should().ContainSingle().Which.Should().Contain("fillfactor=80");
    }

    [Fact]
    public async Task HeldPriceLookup_ReadsOneIndex_NotABitmapAnd()
    {
        var userId = Guid.NewGuid();
        await using (var ctx = fixture.CreateContext())
        {
            ctx.Users.Add(TestEntityFactory.User(userId).Build());
            // Enough products that the planner sees both ProductId and ProductUrlId as selective: 216k points.
            for (var i = 0; i < 200; i++)
            {
                var product = TestEntityFactory.Product(userId).WithCurrency("EUR").Build();
                ctx.Products.Add(product);
                for (var u = 0; u < 3; u++)
                {
                    ctx.ProductUrls.Add(new ProductUrl
                    {
                        Id = Guid.NewGuid(), ProductId = product.Id, Url = $"https://{Guid.NewGuid():N}.example/p",
                        Currency = "EUR", CurrentPrice = 10m
                    });
                }
            }
            await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);

            await ctx.Database.ExecuteSqlAsync(
                $"""
                 INSERT INTO "PricePoints" ("Id","ProductId","ProductUrlId","Price","Currency","RecordedAt","CreatedAt","UpdatedAt")
                 SELECT gen_random_uuid(), u."ProductId", u."Id", 10 + g % 50, 'EUR', now() - g * interval '1 day', now(), now()
                 FROM "ProductUrls" u JOIN "Products" p ON p."Id" = u."ProductId", generate_series(1, 360) g
                 WHERE p."UserId" = {userId}
                 """, TestContext.Current.CancellationToken);
            await ctx.Database.ExecuteSqlRawAsync("""VACUUM ANALYZE "PricePoints" """, TestContext.Current.CancellationToken);
            await ctx.Database.ExecuteSqlRawAsync("""VACUUM ANALYZE "ProductUrls" """, TestContext.Current.CancellationToken);
        }

        var capture = new CommandCapture();
        await using (var ctx = new OphiDbContext(new DbContextOptionsBuilder<OphiDbContext>()
                         .UseNpgsql(fixture.ConnectionString).AddInterceptors(capture).Options))
        {
            // The sparkline loads through PriceSeriesLoader.
            await new GetProducts.Handler(ctx, TimeProvider.System, NullLogger<GetProducts.Handler>.Instance)
                .Handle(new GetProducts.Query(userId, IncludeSparkline: true), TestContext.Current.CancellationToken);
        }

        var held = capture.Commands.Single(c =>
            c.Sql.Contains("FROM \"ProductUrls\"") && c.Sql.Contains("\"RecordedAt\" < @from"));
        var plan = string.Join("\n", await QueryAsync("EXPLAIN " + held.Sql, held.Parameters));

        plan.Should().Contain("IX_PricePoints_ProductUrlId_RecordedAt").And.NotContain("BitmapAnd", plan);
    }

    [Fact]
    public async Task ScrapeHealth_GroupsInSql_OnPostgres()
    {
        var userId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await using (var ctx = fixture.CreateContext())
        {
            ctx.Users.Add(TestEntityFactory.User(userId).Build());
            var product = TestEntityFactory.Product(userId).Build();
            ctx.Products.Add(product);
            foreach (var (success, duration, error) in new[] { (true, 101, null), (true, 205, null), (false, 50, "older"), (false, 60, "newest") })
            {
                ctx.ScrapeLogs.Add(new ScrapeLog
                {
                    Id = Guid.CreateVersion7(), ProductId = product.Id, Success = success, DurationMs = duration,
                    Error = error, StoreDomain = "shop.example"
                });
                // CreatedAt is stamped on save, so one save per row orders them.
                await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);
            }
        }

        await using var read = fixture.CreateContext();
        var result = await new GetScrapeHealth.Handler(read, TimeProvider.System, NullLogger<GetScrapeHealth.Handler>.Instance)
            .Handle(new GetScrapeHealth.Query { UserId = userId }, TestContext.Current.CancellationToken);

        var domain = result.Domains.Should().ContainSingle().Subject;
        domain.TotalScrapes.Should().Be(4);
        domain.SuccessCount.Should().Be(2);
        domain.P50DurationMs.Should().BeApproximately(153, 10);
        domain.LastFailureMessage.Should().Be("newest");
        domain.LastScrapeAt.Should().BeOnOrAfter(now.AddSeconds(-1));
    }

    private async Task<List<string>> QueryAsync(string sql, IEnumerable<NpgsqlParameter>? parameters = null)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var cmd = new NpgsqlCommand(sql, connection);
        cmd.Parameters.AddRange((parameters ?? []).ToArray());
        await using var reader = await cmd.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        var rows = new List<string>();
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
            rows.Add(reader.GetString(0));
        return rows;
    }

    private sealed class CommandCapture : DbCommandInterceptor
    {
        public List<(string Sql, List<NpgsqlParameter> Parameters)> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Commands.Add((command.CommandText,
                command.Parameters.Cast<NpgsqlParameter>().Select(p => p.Clone()).ToList()));
            return ValueTask.FromResult(result);
        }
    }
}
