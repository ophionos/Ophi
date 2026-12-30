using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ophi.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261230011904_ConfirmExistingEmails : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Nothing read the column until now, so it is false in every row. Alert mail now needs it, and
        // these accounts got their mail before.
        migrationBuilder.Sql("UPDATE \"Users\" SET \"EmailVerified\" = true;");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
    }
}
