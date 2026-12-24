using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ophi.Infrastructure.Migrations;

/// <summary>
/// Data only. Percentage-drop alerts now measure from <c>ReferencePrice</c>, which until now held the price
/// at creation (or the percentage itself, when the product had no price) and was not read. Measuring from
/// that would fire alerts for drops of long ago, so every one starts from today's price; 0 is "not known yet".
/// </summary>
public partial class RestartPercentDropReference : Migration
{
    /// <summary>Exposed so the Postgres tier runs the SQL that ships. 2 is <c>AlertCondition.PercentDrop</c>.</summary>
    public const string RestartSql =
        """
        UPDATE "Alerts"
        SET "ReferencePrice" = COALESCE(
                (SELECT p."CurrentPrice" FROM "Products" p WHERE p."Id" = "Alerts"."ProductId"), 0),
            "Currency" = COALESCE(
                (SELECT p."Currency" FROM "Products" p WHERE p."Id" = "Alerts"."ProductId"), "Currency")
        WHERE "Condition" = 2;
        """;

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(RestartSql);

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Nothing read the old values.
    }
}
