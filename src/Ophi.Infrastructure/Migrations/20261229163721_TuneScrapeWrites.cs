using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ophi.Infrastructure.Migrations;

/// <inheritdoc />
public partial class TuneScrapeWrites : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_ScrapeLogs_StoreDomain_CreatedAt",
            table: "ScrapeLogs");

        migrationBuilder.DropIndex(
            name: "IX_ProductUrls_LastCheckedAt",
            table: "ProductUrls");

        migrationBuilder.DropIndex(
            name: "IX_PricePoints_ProductUrlId_RecordedAt",
            table: "PricePoints");

        migrationBuilder.CreateIndex(
            name: "IX_PricePoints_ProductUrlId_RecordedAt",
            table: "PricePoints",
            columns: new[] { "ProductUrlId", "RecordedAt" })
            .Annotation("Npgsql:IndexInclude", new[] { "Price", "Currency" });

        // Free space on each page lets a price check update its row in place (HOT).
        // It applies to pages written from now on; no rewrite is needed.
        migrationBuilder.Sql("""ALTER TABLE "ProductUrls" SET (fillfactor = 80);""");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""ALTER TABLE "ProductUrls" RESET (fillfactor);""");

        migrationBuilder.DropIndex(
            name: "IX_PricePoints_ProductUrlId_RecordedAt",
            table: "PricePoints");

        migrationBuilder.CreateIndex(
            name: "IX_ScrapeLogs_StoreDomain_CreatedAt",
            table: "ScrapeLogs",
            columns: new[] { "StoreDomain", "CreatedAt" });

        migrationBuilder.CreateIndex(
            name: "IX_ProductUrls_LastCheckedAt",
            table: "ProductUrls",
            column: "LastCheckedAt");

        migrationBuilder.CreateIndex(
            name: "IX_PricePoints_ProductUrlId_RecordedAt",
            table: "PricePoints",
            columns: new[] { "ProductUrlId", "RecordedAt" });
    }
}
